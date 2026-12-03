using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace ModUpdater
{
    internal enum UrlResolutionSource
    {
        None,
        InfoJson,
        UserLink,
        KnownMods,
        CatalogMatch
    }

    internal sealed class CatalogCacheFile
    {
        [JsonProperty("fetchedUtc")]
        public string FetchedUtc;

        [JsonProperty("mods")]
        public List<NexusCatalogEntry> Mods;
    }

    // Manages local disk caching of the Nexus Mods Railroader catalog, curated known-mods rules,
    // user-defined links.json overrides, and high-confidence matching for mods missing "url" in Info.json.
    internal static class NexusCatalog
    {
        private const string KnownModsUrl = "https://raw.githubusercontent.com/jamesplotts/modupdater/master/known-mods.json";
        private static readonly TimeSpan CacheTtl = TimeSpan.FromHours(24);
        private static readonly TimeSpan KnownModsTtl = TimeSpan.FromHours(24);

        private static readonly Dictionary<string, string> BuiltinKnownRules =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["rtm.mow/asset-pack"] = "https://www.nexusmods.com/railroader/mods/1020",
                ["rtm.mow.*"] = "https://www.nexusmods.com/railroader/mods/1020",
                ["rex/rrtools"] = "https://www.nexusmods.com/railroader/mods/2094",
                ["seado/world-setup"] = "https://www.nexusmods.com/railroader/mods/2094"
            };

        private static List<NexusCatalogEntry> _cachedCatalog;
        private static DateTime _cachedCatalogUtc;
        private static Dictionary<string, string> _knownRules;
        private static DateTime _knownRulesFetchedUtc;

        public static string DataDirectory
        {
            get
            {
                string dir = Path.Combine(Application.persistentDataPath, "ModUpdater");
                try
                {
                    if (!Directory.Exists(dir))
                        Directory.CreateDirectory(dir);
                }
                catch (Exception ex)
                {
                    ModEntry.Log?.Warning("ModUpdater: could not create data directory: " + ex.Message);
                }
                return dir;
            }
        }

        private static string CatalogCachePath => Path.Combine(DataDirectory, "nexus-catalog.json");
        private static string KnownModsCachePath => Path.Combine(DataDirectory, "known-mods-cache.json");
        public static string UserLinksPath => Path.Combine(DataDirectory, "links.json");

        // Loads user-supplied overrides from links.json (in persistentDataPath/ModUpdater and, if present,
        // next to ModUpdater.dll). Value "" explicitly suppresses automatic matching for that identifier.
        public static Dictionary<string, string> LoadUserLinks()
        {
            var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            try
            {
                string asmPath = typeof(ModEntry).Assembly.Location;
                if (!string.IsNullOrEmpty(asmPath))
                {
                    string modFolderLinks = Path.Combine(Path.GetDirectoryName(asmPath) ?? string.Empty, "links.json");
                    MergeRulesFromFile(modFolderLinks, result);
                }
            }
            catch
            {
                // Ignore assembly path lookup errors.
            }

            MergeRulesFromFile(UserLinksPath, result);
            return result;
        }

        // Ensures curated known-mods rules are loaded (built-in defaults + cached or refreshed GitHub rules).
        public static IEnumerator EnsureKnownModsLoaded(bool allowNetworkRefresh, Action<Dictionary<string, string>> onComplete)
        {
            if (_knownRules == null)
            {
                _knownRules = new Dictionary<string, string>(BuiltinKnownRules, StringComparer.OrdinalIgnoreCase);
                if (TryLoadKnownModsCache(out var diskRules, out DateTime diskTime))
                {
                    foreach (var kv in diskRules)
                        _knownRules[kv.Key] = kv.Value;
                    _knownRulesFetchedUtc = diskTime;
                }
            }

            bool isStale = _knownRulesFetchedUtc == DateTime.MinValue || (DateTime.UtcNow - _knownRulesFetchedUtc) > KnownModsTtl;
            if (allowNetworkRefresh && isStale)
            {
                string remoteText = null;
                yield return NexusClient.FetchText(KnownModsUrl, 6, text => remoteText = text);

                if (!string.IsNullOrWhiteSpace(remoteText) && TryParseRulesJson(remoteText, out var remoteRules))
                {
                    _knownRules = new Dictionary<string, string>(BuiltinKnownRules, StringComparer.OrdinalIgnoreCase);
                    foreach (var kv in remoteRules)
                        _knownRules[kv.Key] = kv.Value;
                    _knownRulesFetchedUtc = DateTime.UtcNow;
                    TrySaveKnownModsCache(remoteText);
                }
            }

            onComplete?.Invoke(_knownRules);
        }

        // Ensures the full Nexus Railroader catalog is available (in-memory -> 24h disk cache -> live GraphQL fetch).
        public static IEnumerator EnsureCatalogLoaded(
            bool forceRefresh,
            Action<int, int> onProgress,
            Action<List<NexusCatalogEntry>, string> onComplete)
        {
            if (!forceRefresh)
            {
                if (_cachedCatalog != null && _cachedCatalog.Count > 0 && (DateTime.UtcNow - _cachedCatalogUtc) <= CacheTtl)
                {
                    onComplete?.Invoke(_cachedCatalog, null);
                    yield break;
                }

                if (TryLoadCatalogCache(out var diskCatalog, out DateTime diskTime) &&
                    (DateTime.UtcNow - diskTime) <= CacheTtl)
                {
                    _cachedCatalog = diskCatalog;
                    _cachedCatalogUtc = diskTime;
                    onComplete?.Invoke(_cachedCatalog, null);
                    yield break;
                }
            }

            List<NexusCatalogEntry> fetched = null;
            string error = null;
            yield return NexusClient.FetchRailroaderCatalog(onProgress, (mods, err) =>
            {
                fetched = mods;
                error = err;
            });

            if (fetched != null && fetched.Count > 0 && string.IsNullOrEmpty(error))
            {
                _cachedCatalog = fetched;
                _cachedCatalogUtc = DateTime.UtcNow;
                TrySaveCatalogCache(fetched, _cachedCatalogUtc);
                onComplete?.Invoke(_cachedCatalog, null);
                yield break;
            }

            // Network refresh failed: fall back to stale cache if we have one.
            if (_cachedCatalog != null && _cachedCatalog.Count > 0)
            {
                onComplete?.Invoke(_cachedCatalog, null);
                yield break;
            }
            if (TryLoadCatalogCache(out var staleCatalog, out DateTime staleTime))
            {
                _cachedCatalog = staleCatalog;
                _cachedCatalogUtc = staleTime;
                onComplete?.Invoke(_cachedCatalog, null);
                yield break;
            }

            onComplete?.Invoke(null, error);
        }

        // Looks up an identifier against a rule table supporting exact matches and trailing '*' prefix wildcards.
        public static bool TryLookupRule(Dictionary<string, string> rules, string identifier, out string url)
        {
            url = null;
            if (rules == null || rules.Count == 0 || string.IsNullOrWhiteSpace(identifier))
                return false;

            string id = identifier.Trim();
            if (rules.TryGetValue(id, out string exact))
            {
                url = exact?.Trim() ?? string.Empty;
                return true;
            }

            int bestPrefixLen = -1;
            string bestUrl = null;
            foreach (var kv in rules)
            {
                string pattern = kv.Key;
                if (string.IsNullOrEmpty(pattern) || !pattern.EndsWith("*", StringComparison.Ordinal))
                    continue;
                string prefix = pattern.Substring(0, pattern.Length - 1);
                if (prefix.Length > bestPrefixLen && id.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                {
                    bestPrefixLen = prefix.Length;
                    bestUrl = kv.Value?.Trim() ?? string.Empty;
                }
            }

            if (bestPrefixLen >= 0)
            {
                url = bestUrl;
                return true;
            }

            return false;
        }

        private static void MergeRulesFromFile(string path, Dictionary<string, string> target)
        {
            if (string.IsNullOrEmpty(path) || !File.Exists(path))
                return;

            try
            {
                string text = File.ReadAllText(path);
                if (TryParseRulesJson(text, out var parsed))
                {
                    foreach (var kv in parsed)
                        target[kv.Key] = kv.Value;
                }
            }
            catch (Exception ex)
            {
                ModEntry.Log?.Warning($"ModUpdater: failed to read {path}: {ex.Message}");
            }
        }

        private static bool TryParseRulesJson(string json, out Dictionary<string, string> rules)
        {
            rules = null;
            if (string.IsNullOrWhiteSpace(json))
                return false;

            try
            {
                JObject root = JObject.Parse(json);
                JObject rulesObj = root["rules"] as JObject ?? root;
                var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (JProperty prop in rulesObj.Properties())
                {
                    if (prop.Value.Type == JTokenType.String)
                        map[prop.Name] = prop.Value.Value<string>() ?? string.Empty;
                }
                rules = map;
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static bool TryLoadKnownModsCache(out Dictionary<string, string> rules, out DateTime fetchedUtc)
        {
            rules = null;
            fetchedUtc = DateTime.MinValue;
            try
            {
                string path = KnownModsCachePath;
                if (!File.Exists(path))
                    return false;
                string text = File.ReadAllText(path);
                if (!TryParseRulesJson(text, out rules))
                    return false;
                fetchedUtc = File.GetLastWriteTimeUtc(path);
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static void TrySaveKnownModsCache(string rawJson)
        {
            try
            {
                File.WriteAllText(KnownModsCachePath, rawJson);
            }
            catch (Exception ex)
            {
                ModEntry.Log?.Warning("ModUpdater: could not save known-mods cache: " + ex.Message);
            }
        }

        private static bool TryLoadCatalogCache(out List<NexusCatalogEntry> mods, out DateTime fetchedUtc)
        {
            mods = null;
            fetchedUtc = DateTime.MinValue;
            try
            {
                string path = CatalogCachePath;
                if (!File.Exists(path))
                    return false;
                string text = File.ReadAllText(path);
                CatalogCacheFile cache = JsonConvert.DeserializeObject<CatalogCacheFile>(text);
                if (cache == null || cache.Mods == null || cache.Mods.Count == 0)
                    return false;

                if (!DateTime.TryParse(cache.FetchedUtc, null, System.Globalization.DateTimeStyles.RoundtripKind, out fetchedUtc))
                    fetchedUtc = File.GetLastWriteTimeUtc(path);

                mods = cache.Mods;
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static void TrySaveCatalogCache(List<NexusCatalogEntry> mods, DateTime fetchedUtc)
        {
            try
            {
                CatalogCacheFile cache = new CatalogCacheFile
                {
                    FetchedUtc = fetchedUtc.ToString("O"),
                    Mods = mods
                };
                File.WriteAllText(CatalogCachePath, JsonConvert.SerializeObject(cache));
            }
            catch (Exception ex)
            {
                ModEntry.Log?.Warning("ModUpdater: could not save Nexus catalog cache: " + ex.Message);
            }
        }
    }

    // High-confidence matcher pairing installed mods (missing Info.json "url") against the Nexus Railroader catalog.
    internal static class NexusCatalogMatcher
    {
        private static readonly Regex TagRegex = new Regex(
            @"\s*[\(\[](?:mow|mow compatible|mow ready|pre-?mow|updated|wip|beta|deprecated|ret|rd|v?\d+(?:\.\d+)*)[\)\]]",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex VersionTokenRegex = new Regex(
            @"\bv\d+(?:\.\d+)*\b",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex PossessiveRegex = new Regex(
            @"\b\w+'s\b",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex NonAlnumRegex = new Regex(
            @"[^a-z0-9]+",
            RegexOptions.Compiled);

        private static readonly HashSet<string> AuthorStopWords = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "the", "and", "mod", "mods", "modding", "dev", "development",
            "team", "original", "contributors", "railroader", "by", "of"
        };

        public static bool TryMatch(
            IReadOnlyList<NexusCatalogEntry> catalog,
            string localName,
            string localAuthor,
            string localIdentifier,
            out NexusCatalogEntry matched)
        {
            matched = null;
            if (catalog == null || catalog.Count == 0 || string.IsNullOrWhiteSpace(localName))
                return false;

            double bestTotal = 0.0, bestTitle = 0.0, bestAuthor = 0.0;
            NexusCatalogEntry bestEntry = null;

            double secondTotal = 0.0, secondTitle = 0.0;

            for (int i = 0; i < catalog.Count; i++)
            {
                NexusCatalogEntry entry = catalog[i];
                if (entry == null || entry.Id <= 0 || string.IsNullOrWhiteSpace(entry.Name))
                    continue;

                double ts = ComputeTitleScore(localName, entry.Name);
                if (ts < 0.45)
                    continue;

                double aus = ComputeAuthorScore(localAuthor, localIdentifier, entry.Author, entry.Uploader);
                double total = aus >= 0.75
                    ? ts * 0.75 + aus * 0.25 + (ts >= 0.90 ? 0.10 : 0.0)
                    : ts * 0.85;

                bool isBetter = bestEntry == null
                    || total > bestTotal
                    || (Math.Abs(total - bestTotal) < 1e-6 && ts > bestTitle)
                    || (Math.Abs(total - bestTotal) < 1e-6 && Math.Abs(ts - bestTitle) < 1e-6 && aus > bestAuthor);

                if (isBetter)
                {
                    if (bestEntry != null)
                    {
                        secondTotal = bestTotal;
                        secondTitle = bestTitle;
                    }
                    bestTotal = total;
                    bestTitle = ts;
                    bestAuthor = aus;
                    bestEntry = entry;
                }
                else if (total > secondTotal)
                {
                    secondTotal = total;
                    secondTitle = ts;
                }
            }

            if (bestEntry == null)
                return false;

            double margin = bestTotal - secondTotal;

            // Safety guard: if two different Nexus mods have an exact title match (e.g. a fork sharing the exact name),
            // require an exact author/uploader match (1.0) rather than guessing.
            if (secondTitle >= 0.95 && bestAuthor < 1.0)
                return false;

            bool confident =
                (bestTitle >= 0.80 && bestAuthor >= 0.75 && margin >= 0.08) ||
                (bestTitle >= 0.95 && margin >= 0.10 && secondTitle < 0.95);

            if (!confident)
                return false;

            matched = bestEntry;
            return true;
        }

        private static string CleanTitle(string s)
        {
            if (string.IsNullOrEmpty(s))
                return string.Empty;
            string cleaned = s.Replace('\u2019', '\'').Replace('\u2018', '\'');
            cleaned = TagRegex.Replace(cleaned, string.Empty);
            cleaned = VersionTokenRegex.Replace(cleaned, string.Empty);
            return cleaned.Trim();
        }

        private static string NormAlnum(string cleaned)
        {
            return NonAlnumRegex.Replace(cleaned.ToLowerInvariant(), string.Empty);
        }

        private static HashSet<string> NormTokenSet(string cleaned)
        {
            var set = new HashSet<string>(StringComparer.Ordinal);
            foreach (string part in NonAlnumRegex.Split(cleaned.ToLowerInvariant()))
            {
                if (part.Length > 0)
                    set.Add(part);
            }
            return set;
        }

        private static HashSet<string> NormAuthorTokens(string s)
        {
            var set = new HashSet<string>(StringComparer.Ordinal);
            if (string.IsNullOrWhiteSpace(s))
                return set;

            foreach (string part in NonAlnumRegex.Split(s.ToLowerInvariant()))
            {
                if (part.Length >= 2 && !AuthorStopWords.Contains(part))
                    set.Add(part);
            }
            return set;
        }

        private static double ComputeTitleScore(string localName, string nexusName)
        {
            string lc = CleanTitle(localName);
            string nc = CleanTitle(nexusName);
            string la = NormAlnum(lc);
            string na = NormAlnum(nc);
            if (la.Length == 0 || na.Length == 0)
                return 0.0;

            if (la == na)
                return 1.0;

            string lcNoPoss = PossessiveRegex.Replace(lc, string.Empty);
            string ncNoPoss = PossessiveRegex.Replace(nc, string.Empty);
            string laNoPoss = NormAlnum(lcNoPoss);
            string naNoPoss = NormAlnum(ncNoPoss);
            if (laNoPoss.Length > 0 && naNoPoss.Length > 0 && laNoPoss == naNoPoss)
                return 0.96;

            HashSet<string> lt = NormTokenSet(lc);
            HashSet<string> nt = NormTokenSet(nc);
            if (lt.Count == 0 || nt.Count == 0)
                return 0.0;

            int inter = 0;
            foreach (string t in lt)
            {
                if (nt.Contains(t))
                    inter++;
            }

            int union = lt.Count + nt.Count - inter;
            double jaccard = (double)inter / union;
            if (jaccard >= 1.0)
                return 0.98;

            double recallLocal = (double)inter / lt.Count;
            double recallNexus = (double)inter / nt.Count;
            if (recallLocal >= 1.0 && lt.Count >= 2)
                return 0.75 + 0.20 * recallNexus;

            HashSet<string> ltNp = NormTokenSet(lcNoPoss);
            HashSet<string> ntNp = NormTokenSet(ncNoPoss);
            if (ltNp.Count > 0 && ltNp.Count == ntNp.Count && ltNp.SetEquals(ntNp))
                return 0.94;

            if (la.Length >= 6 && (na.Contains(la) || la.Contains(na)))
            {
                double ratio = (double)Math.Min(la.Length, na.Length) / Math.Max(la.Length, na.Length);
                if (ratio >= 0.75)
                    return 0.85 * ratio + 0.10;
            }

            return jaccard * 0.85;
        }

        private static double ComputeAuthorScore(string modAuthor, string modId, string nexusAuthor, string nexusUploader)
        {
            HashSet<string> localTokens = NormAuthorTokens(modAuthor);
            string nsAlnum = string.Empty;
            if (!string.IsNullOrEmpty(modId))
            {
                int slash = modId.IndexOf('/');
                if (slash > 0)
                {
                    string ns = modId.Substring(0, slash);
                    nsAlnum = NormAlnum(ns);
                    foreach (string t in NormAuthorTokens(ns))
                        localTokens.Add(t);
                }
            }

            if (localTokens.Count == 0 && nsAlnum.Length == 0)
                return 0.0;

            string nxAlnumA = NormAlnum(nexusAuthor ?? string.Empty);
            string nxAlnumU = NormAlnum(nexusUploader ?? string.Empty);
            string localFull = NormAlnum(modAuthor ?? string.Empty);

            if (localFull.Length > 0 && (localFull == nxAlnumA || localFull == nxAlnumU))
                return 1.0;

            if (nsAlnum.Length >= 3 && (nsAlnum == nxAlnumA || nsAlnum == nxAlnumU))
                return 1.0;

            HashSet<string> nxTokens = NormAuthorTokens(nexusAuthor);
            foreach (string t in NormAuthorTokens(nexusUploader))
                nxTokens.Add(t);

            foreach (string lt in localTokens)
            {
                if (nxTokens.Contains(lt))
                    return 0.85;
            }

            foreach (string lt in localTokens)
            {
                if (lt.Length < 3)
                    continue;
                foreach (string nt in nxTokens)
                {
                    if (nt.Length < 3)
                        continue;
                    if (nt.StartsWith(lt, StringComparison.Ordinal) || lt.StartsWith(nt, StringComparison.Ordinal))
                        return 0.75;
                }
            }

            return 0.0;
        }
    }
}
