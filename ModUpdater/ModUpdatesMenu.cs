using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using AssetPack.Common;
using Model.Database;
using TMPro;
using UI.Builder;
using UI.Menu;
using UnityEngine;

namespace ModUpdater
{
    // Main Menu panel listing all installed external mods:
    //  1. Updatable mods at the very top
    //  2. Up-to-date mods next
    //  3. Non-Nexus URL / lookup errors
    //  4. Mods missing "url" in Info.json with a prominent visual error message
    // Companion packs sharing the same Nexus Mods URL are grouped into a single entry
    // using the highest installed version across the group.
    internal sealed class ModUpdatesMenu : BuilderMenuBase<ModUpdatesMenu>
    {
        private const string ColorMuted = "#888888";
        private const string ColorError = "#FF6B6B";
        private const string ColorWarning = "#FFB454";
        private const string ColorSuccess = "#7ED37E";
        private const string ColorLink = "#8FB4CC";

        private readonly UIScrollViewState _scrollState = new UIScrollViewState();
        private readonly List<ModRowEntry> _entries = new List<ModRowEntry>();

        private Coroutine _checkCoroutine;
        private bool _isChecking;
        private string _globalError;
        private string _searchQuery = string.Empty;
        private DateTime? _lastCheckedLocal;

        protected override Vector2 PreferredSize => new Vector2(820f, 640f);
        protected override string PanelTitle => "Mod Updates";
        protected override string BackButtonTitle => "Back";
        protected override string ForwardButtonTitle => "Refresh";

        protected override void OnEnable()
        {
            base.OnEnable();
            StartCheck();
        }

        protected override void OnDisable()
        {
            CancelCheck();
            base.OnDisable();
        }

        public override void DidPop()
        {
            CancelCheck();
            base.DidPop();
        }

        protected override void PerformForwardAction()
        {
            if (!_isChecking)
                StartCheck();
        }

        private void CancelCheck()
        {
            if (_checkCoroutine != null)
            {
                StopCoroutine(_checkCoroutine);
                _checkCoroutine = null;
            }
            _isChecking = false;
        }

        private void StartCheck()
        {
            CancelCheck();
            _globalError = null;
            _entries.Clear();

            AssetPackManager manager = AssetPackManager.Shared;
            if (manager == null)
            {
                _globalError = "AssetPackManager is not available.";
                RebuildPanel();
                return;
            }

            HashSet<string> devPacks = new HashSet<string>(
                manager.AvailableDevPacks() ?? Enumerable.Empty<string>(),
                StringComparer.OrdinalIgnoreCase);

            // Group companion packs that point to the same Nexus Mods page (e.g. SCOLD, RTM).
            var nexusGroups = new Dictionary<string, List<PackMember>>(StringComparer.OrdinalIgnoreCase);
            var nexusMeta = new Dictionary<string, (string Domain, int ModId)>(StringComparer.OrdinalIgnoreCase);
            List<(string GameDomain, int ModId)> nexusTargets = new List<(string, int)>();

            foreach (var kv in manager.AvailablePacks)
            {
                AssetPackManager.DiscoveredPack pack = kv.Value;
                if (pack == null || pack.Info == null)
                    continue;
                if (pack.IsCorePack || pack.IsBuiltin)
                    continue;

                AssetPackInfo info = pack.Info;
                string url = info.Url?.Trim();
                bool isDev = devPacks.Contains(info.Identifier);

                PackMember member = new PackMember
                {
                    Identifier = info.Identifier ?? kv.Key,
                    Name = string.IsNullOrWhiteSpace(info.Name) ? info.Identifier : info.Name,
                    Author = info.Author?.Trim(),
                    Version = info.Version?.Trim() ?? string.Empty,
                    Url = url,
                    IsDevPack = isDev
                };

                if (string.IsNullOrWhiteSpace(url))
                {
                    _entries.Add(new ModRowEntry
                    {
                        Identifier = member.Identifier,
                        Name = member.Name,
                        Author = member.Author,
                        InstalledVersion = member.Version,
                        Url = null,
                        IsDevPack = member.IsDevPack,
                        Packs = new List<PackMember> { member },
                        State = RowState.MissingUrl,
                        DetailMessage = "Error: Info.json is missing the \"url\" field — cannot check Nexus Mods for updates."
                    });
                }
                else if (VersionComparer.TryParseNexusUrl(url, out string domain, out int modId))
                {
                    string key = NexusQueryResult.Key(domain, modId);
                    if (!nexusGroups.TryGetValue(key, out List<PackMember> list))
                    {
                        list = new List<PackMember>();
                        nexusGroups[key] = list;
                        nexusMeta[key] = (domain, modId);
                        nexusTargets.Add((domain, modId));
                    }
                    list.Add(member);
                }
                else
                {
                    _entries.Add(new ModRowEntry
                    {
                        Identifier = member.Identifier,
                        Name = member.Name,
                        Author = member.Author,
                        InstalledVersion = member.Version,
                        Url = url,
                        IsDevPack = member.IsDevPack,
                        Packs = new List<PackMember> { member },
                        State = RowState.NonNexusUrl,
                        DetailMessage = "URL is not a Nexus Mods mod page; automatic version check skipped."
                    });
                }
            }

            foreach (var kv in nexusGroups)
            {
                List<PackMember> members = kv.Value;
                // Sort members so the primary pack comes first: highest version, then shortest identifier, then name.
                members.Sort((a, b) =>
                {
                    int v = VersionComparer.CompareOrder(b.Version, a.Version);
                    if (v != 0)
                        return v;
                    int len = a.Identifier.Length.CompareTo(b.Identifier.Length);
                    if (len != 0)
                        return len;
                    return string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
                });

                PackMember primary = members[0];
                (string domain, int modId) = nexusMeta[kv.Key];
                string overallVersion = VersionComparer.PickHighest(members.Select(m => m.Version));
                if (string.IsNullOrEmpty(overallVersion))
                    overallVersion = primary.Version;

                _entries.Add(new ModRowEntry
                {
                    Identifier = primary.Identifier,
                    Name = primary.Name,
                    Author = primary.Author,
                    InstalledVersion = overallVersion,
                    Url = VersionComparer.BuildNexusModUrl(domain, modId),
                    IsDevPack = members.Any(m => m.IsDevPack),
                    GameDomain = domain,
                    NexusModId = modId,
                    Packs = members,
                    State = RowState.Checking
                });
            }

            SortEntries();

            if (nexusTargets.Count == 0)
            {
                _isChecking = false;
                _lastCheckedLocal = DateTime.Now;
                RebuildPanel();
                return;
            }

            _isChecking = true;
            RebuildPanel();
            _checkCoroutine = StartCoroutine(NexusClient.FetchMods(nexusTargets, OnNexusResult));
        }

        private void OnNexusResult(NexusQueryResult result)
        {
            _checkCoroutine = null;
            _isChecking = false;
            _lastCheckedLocal = DateTime.Now;
            _globalError = result.Error;

            foreach (ModRowEntry entry in _entries)
            {
                if (entry.State != RowState.Checking)
                    continue;

                if (!string.IsNullOrEmpty(result.Error))
                {
                    entry.State = RowState.CheckError;
                    entry.DetailMessage = "Could not reach Nexus Mods to check this mod.";
                    continue;
                }

                string key = NexusQueryResult.Key(entry.GameDomain, entry.NexusModId);
                if (!result.Mods.TryGetValue(key, out NexusModInfo remote))
                {
                    entry.State = RowState.CheckError;
                    entry.DetailMessage = $"Nexus mod #{entry.NexusModId} was not found (hidden, removed, or invalid ID).";
                    continue;
                }

                entry.NexusName = remote.Name;
                entry.NexusVersion = remote.Version;
                entry.NexusStatus = remote.Status;
                entry.UpdatedAt = remote.UpdatedAt;

                // For multi-pack Nexus mods (e.g. SCOLD), use the Nexus mod title when available
                // so the grouped row clearly represents the overall mod rather than just one sub-pack.
                if (entry.Packs.Count > 1 && !string.IsNullOrWhiteSpace(remote.Name))
                    entry.Name = remote.Name.Trim();

                VersionCompareOutcome cmp = VersionComparer.Compare(entry.InstalledVersion, remote.Version);
                switch (cmp)
                {
                    case VersionCompareOutcome.UpdateAvailable:
                        entry.State = RowState.UpdateAvailable;
                        break;
                    case VersionCompareOutcome.UpToDate:
                        entry.State = RowState.UpToDate;
                        break;
                    case VersionCompareOutcome.LocalNewer:
                        entry.State = RowState.UpToDate;
                        entry.LocalIsAhead = true;
                        break;
                    default:
                        entry.State = RowState.CheckError;
                        entry.DetailMessage = $"Could not compare installed version ({entry.InstalledVersion}) with Nexus version ({remote.Version ?? "none"}).";
                        break;
                }
            }

            SortEntries();
            RebuildPanel();
        }

        private void SortEntries()
        {
            _entries.Sort((a, b) =>
            {
                int r = Rank(a.State).CompareTo(Rank(b.State));
                if (r != 0)
                    return r;
                return string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
            });
        }

        private static int Rank(RowState state)
        {
            switch (state)
            {
                case RowState.UpdateAvailable: return 0;
                case RowState.Checking: return 1;
                case RowState.UpToDate: return 2;
                case RowState.CheckError: return 3;
                case RowState.NonNexusUrl: return 4;
                case RowState.MissingUrl: return 5;
                default: return 6;
            }
        }

        protected override void BuildPanelContent(UIPanelBuilder builder)
        {
            RenderSummaryHeader(builder);
            builder.Spacer(8f);

            builder.AddFilterField(
                _searchQuery,
                q =>
                {
                    _searchQuery = q ?? string.Empty;
                    RebuildPanel();
                },
                "Filter mods by name, author, or identifier...",
                false);

            builder.Spacer(6f);

            if (!string.IsNullOrEmpty(_globalError))
            {
                builder.AddLabel($"<color={ColorError}><b>Error:</b> {Escape(_globalError)}</color>");
                builder.Spacer(6f);
            }

            builder.VScrollView(RenderScrollBody, _scrollState).FlexibleHeight(10000f);
        }

        private void RenderSummaryHeader(UIPanelBuilder builder)
        {
            int updates = _entries.Count(e => e.State == RowState.UpdateAvailable);
            int upToDate = _entries.Count(e => e.State == RowState.UpToDate);
            int missingUrl = _entries.Count(e => e.State == RowState.MissingUrl);
            int otherIssues = _entries.Count(e => e.State == RowState.CheckError || e.State == RowState.NonNexusUrl);
            int checking = _entries.Count(e => e.State == RowState.Checking);

            List<string> parts = new List<string>();
            if (_isChecking)
            {
                parts.Add($"<color={ColorWarning}><b>Checking {checking} Nexus mod(s)...</b></color>");
            }
            else if (updates > 0)
            {
                parts.Add($"<color={ColorWarning}><b>{updates} {(updates == 1 ? "update" : "updates")} available</b></color>");
            }
            else if (upToDate > 0)
            {
                parts.Add($"<color={ColorSuccess}><b>All tracked mods up to date</b></color>");
            }

            if (upToDate > 0)
                parts.Add($"<color={ColorSuccess}>{upToDate} up to date</color>");

            if (missingUrl > 0)
                parts.Add($"<color={ColorError}><b>{missingUrl} missing \"url\" in Info.json</b></color>");

            if (otherIssues > 0)
                parts.Add($"<color={ColorMuted}>{otherIssues} unchecked</color>");

            if (_entries.Count == 0)
                parts.Add($"<color={ColorMuted}>No external mods installed.</color>");

            string summary = string.Join($"  <color={ColorMuted}>·</color>  ", parts);
            if (_lastCheckedLocal.HasValue && !_isChecking)
                summary += $"  <size=80%><color={ColorMuted}>(checked {_lastCheckedLocal.Value:HH:mm:ss})</color></size>";

            builder.AddLabel(summary);
        }

        private void RenderScrollBody(UIPanelBuilder scroll)
        {
            scroll.ConfigureLayout(6f, new RectOffset(0, 18, 0, 8), null);
            List<ModRowEntry> visible = FilterEntries(_entries, _searchQuery);

            if (visible.Count == 0)
            {
                string msg = _entries.Count == 0
                    ? "<i>No external mods found in Mods or ModDev.</i>"
                    : "<i>No mods match the current filter.</i>";
                scroll.AddLabel(msg);
                return;
            }

            RenderGroup(
                scroll,
                visible.Where(e => e.State == RowState.UpdateAvailable).ToList(),
                $"<color={ColorWarning}>Updates Available</color>",
                null);

            RenderGroup(
                scroll,
                visible.Where(e => e.State == RowState.Checking).ToList(),
                $"<color={ColorWarning}>Checking Nexus Mods...</color>",
                null);

            RenderGroup(
                scroll,
                visible.Where(e => e.State == RowState.UpToDate).ToList(),
                $"<color={ColorSuccess}>Up to Date</color>",
                null);

            RenderGroup(
                scroll,
                visible.Where(e => e.State == RowState.CheckError || e.State == RowState.NonNexusUrl).ToList(),
                $"<color={ColorWarning}>Could Not Check / Non-Nexus URL</color>",
                null);

            RenderGroup(
                scroll,
                visible.Where(e => e.State == RowState.MissingUrl).ToList(),
                $"<color={ColorError}>Missing \"url\" in Info.json</color>",
                $"<size=85%><color={ColorError}>These mods cannot be checked for updates because their Info.json has no \"url\" field. " +
                "Mod authors: add \"url\": \"https://www.nexusmods.com/railroader/mods/<id>\" to Info.json.</color></size>");
        }

        private static void RenderGroup(
            UIPanelBuilder scroll,
            List<ModRowEntry> rows,
            string title,
            string noticeMarkup)
        {
            if (rows.Count == 0)
                return;

            scroll.AddSection($"{title} ({rows.Count})");
            if (!string.IsNullOrEmpty(noticeMarkup))
            {
                scroll.AddLabel(noticeMarkup);
                scroll.Spacer(4f);
            }

            for (int i = 0; i < rows.Count; i++)
            {
                RenderModRow(scroll, rows[i]);
                if (i < rows.Count - 1)
                    scroll.AddHRule();
            }

            scroll.Spacer(10f);
        }

        private static void RenderModRow(UIPanelBuilder scroll, ModRowEntry entry)
        {
            string devTag = entry.IsDevPack ? $" <size=80%><color={ColorMuted}>[ModDev]</color></size>" : string.Empty;
            string packsTag = entry.Packs.Count > 1
                ? $" <size=80%><color={ColorMuted}>({entry.Packs.Count} packs)</color></size>"
                : string.Empty;
            string metaLine = BuildMetaLine(entry);

            scroll.HStack(h =>
            {
                h.VStack(left =>
                {
                    string prefix = entry.State == RowState.MissingUrl
                        ? $"<color={ColorError}><b>[!]</b></color> "
                        : entry.State == RowState.UpdateAvailable
                            ? $"<color={ColorWarning}><b>[UPDATE]</b></color> "
                            : string.Empty;

                    left.AddLabel($"{prefix}<b>{Escape(entry.Name)}</b>{packsTag}{devTag}");
                    left.AddLabel(metaLine);

                    if (entry.Packs.Count > 1)
                    {
                        left.AddLabel($"<size=78%><color={ColorMuted}>{Escape(BuildGroupedPacksLine(entry.Packs))}</color></size>");
                    }

                    if (entry.State == RowState.MissingUrl)
                    {
                        left.AddLabel(
                            $"<size=85%><color={ColorError}><b>Error:</b> Missing \"url\" in Info.json — cannot check Nexus Mods for updates.</color></size>");
                    }
                    else if (!string.IsNullOrEmpty(entry.DetailMessage))
                    {
                        string color = entry.State == RowState.CheckError ? ColorError : ColorWarning;
                        left.AddLabel($"<size=85%><color={color}>{Escape(entry.DetailMessage)}</color></size>");
                    }
                }).FlexibleWidth(1f);

                h.Spacer(10f);

                h.VStack(right =>
                {
                    RenderRightColumn(right, entry);
                }).Width(210f);
            });
        }

        private static string BuildGroupedPacksLine(List<PackMember> packs)
        {
            const int maxShown = 3;
            IEnumerable<string> shown = packs
                .Take(maxShown)
                .Select(p => string.IsNullOrEmpty(p.Version) ? p.Identifier : $"{p.Identifier} ({p.Version})");
            string summary = "Packs: " + string.Join(", ", shown);
            if (packs.Count > maxShown)
                summary += $" (+{packs.Count - maxShown} more)";
            return summary;
        }

        private static void RenderRightColumn(UIPanelBuilder right, ModRowEntry entry)
        {
            switch (entry.State)
            {
                case RowState.UpdateAvailable:
                {
                    right.AddLabel(
                        $"<color={ColorMuted}>{Escape(entry.InstalledVersion)}</color>  →  <color={ColorWarning}><b>{Escape(entry.NexusVersion)}</b></color>",
                        t => t.alignment = TextAlignmentOptions.Right);

                    string filesUrl = VersionComparer.BuildNexusFilesUrl(entry.GameDomain, entry.NexusModId);
                    string tip = BuildNexusTooltip(entry);
                    right.HStack(btns =>
                    {
                        btns.Spacer();
                        btns.AddButtonCompact("Open Nexus", () => Application.OpenURL(filesUrl))
                            .Tooltip("Open Nexus Mods Files Tab", tip);
                    });
                    break;
                }

                case RowState.UpToDate:
                {
                    string verText = entry.LocalIsAhead
                        ? $"<color={ColorSuccess}><b>{Escape(entry.InstalledVersion)}</b></color> <size=80%><color={ColorMuted}>(Nexus: {Escape(entry.NexusVersion)})</color></size>"
                        : $"<color={ColorSuccess}><b>{Escape(entry.InstalledVersion)}</b></color> <size=80%><color={ColorSuccess}>Up to date</color></size>";

                    right.AddLabel(verText, t => t.alignment = TextAlignmentOptions.Right);

                    string modUrl = VersionComparer.BuildNexusModUrl(entry.GameDomain, entry.NexusModId);
                    right.HStack(btns =>
                    {
                        btns.Spacer();
                        btns.AddButtonCompact("Nexus", () => Application.OpenURL(modUrl))
                            .Tooltip("Open Nexus Mods Page", BuildNexusTooltip(entry));
                    });
                    break;
                }

                case RowState.Checking:
                {
                    right.AddLabel(
                        $"<color={ColorMuted}>{Escape(entry.InstalledVersion)}</color>\n<size=80%><color={ColorWarning}>Checking...</color></size>",
                        t => t.alignment = TextAlignmentOptions.Right);
                    break;
                }

                case RowState.MissingUrl:
                {
                    right.AddLabel(
                        $"<color={ColorError}><b>MISSING URL</b></color>\n<size=80%><color={ColorMuted}>Installed: {Escape(entry.InstalledVersion)}</color></size>",
                        t => t.alignment = TextAlignmentOptions.Right)
                        .Tooltip(
                            "Missing \"url\" in Info.json",
                            $"This mod's Info.json ({entry.Identifier}) has no \"url\" field.\n\n" +
                            "Mod authors can enable update checks by adding:\n" +
                            "\"url\": \"https://www.nexusmods.com/railroader/mods/<id>\"");
                    break;
                }

                case RowState.CheckError:
                case RowState.NonNexusUrl:
                {
                    string badge = entry.State == RowState.CheckError
                        ? $"<color={ColorError}><b>CHECK FAILED</b></color>"
                        : $"<color={ColorWarning}><b>NON-NEXUS URL</b></color>";
                    right.AddLabel(
                        $"{badge}\n<size=80%><color={ColorMuted}>Installed: {Escape(entry.InstalledVersion)}</color></size>",
                        t => t.alignment = TextAlignmentOptions.Right);

                    if (!string.IsNullOrEmpty(entry.Url))
                    {
                        string targetUrl = entry.Url;
                        right.HStack(btns =>
                        {
                            btns.Spacer();
                            btns.AddButtonCompact("Open URL", () => Application.OpenURL(targetUrl));
                        });
                    }
                    break;
                }
            }
        }

        private static string BuildMetaLine(ModRowEntry entry)
        {
            List<string> bits = new List<string>();
            if (!string.IsNullOrEmpty(entry.Author))
                bits.Add(Escape(entry.Author));
            if (entry.Packs.Count == 1)
                bits.Add(Escape(entry.Identifier));

            string baseMeta = string.Join(" · ", bits);
            if (!string.IsNullOrEmpty(entry.Url))
            {
                string sep = string.IsNullOrEmpty(baseMeta) ? string.Empty : " · ";
                return $"<size=80%><color={ColorMuted}>{baseMeta}{sep}</color><color={ColorLink}>{UIPanelBuilder.UrlLinkMarkup(entry.Url)}</color></size>";
            }

            return $"<size=80%><color={ColorMuted}>{baseMeta}</color></size>";
        }

        private static string BuildNexusTooltip(ModRowEntry entry)
        {
            List<string> lines = new List<string>();
            if (!string.IsNullOrEmpty(entry.NexusName))
                lines.Add(entry.NexusName);
            lines.Add($"Installed: {entry.InstalledVersion}");
            if (!string.IsNullOrEmpty(entry.NexusVersion))
                lines.Add($"Nexus latest: {entry.NexusVersion}");
            if (!string.IsNullOrEmpty(entry.UpdatedAt) &&
                DateTime.TryParse(entry.UpdatedAt, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal, out DateTime dt))
            {
                lines.Add($"Updated: {dt.ToLocalTime():yyyy-MM-dd HH:mm}");
            }
            if (entry.LocalIsAhead)
                lines.Add("Installed version is newer than the Nexus page version.");

            if (entry.Packs.Count > 1)
            {
                lines.Add(string.Empty);
                lines.Add($"Grouped packs ({entry.Packs.Count}):");
                const int maxTooltipPacks = 12;
                foreach (PackMember p in entry.Packs.Take(maxTooltipPacks))
                    lines.Add($"- {p.Name} ({p.Identifier} {p.Version})");
                if (entry.Packs.Count > maxTooltipPacks)
                    lines.Add($"... and {entry.Packs.Count - maxTooltipPacks} more");
            }

            return string.Join("\n", lines);
        }

        private static List<ModRowEntry> FilterEntries(List<ModRowEntry> all, string query)
        {
            if (string.IsNullOrWhiteSpace(query))
                return all;

            string q = query.Trim();
            return all.Where(e =>
                Contains(e.Name, q) ||
                Contains(e.Author, q) ||
                Contains(e.Identifier, q) ||
                Contains(e.Url, q) ||
                Contains(e.NexusName, q) ||
                e.Packs.Any(p =>
                    Contains(p.Name, q) ||
                    Contains(p.Author, q) ||
                    Contains(p.Identifier, q))).ToList();
        }

        private static bool Contains(string haystack, string needle)
        {
            return !string.IsNullOrEmpty(haystack) &&
                   haystack.IndexOf(needle, StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static string Escape(string s)
        {
            if (string.IsNullOrEmpty(s))
                return string.Empty;
            return s.Replace("<", "<\u200B");
        }

        private enum RowState
        {
            UpdateAvailable,
            Checking,
            UpToDate,
            CheckError,
            NonNexusUrl,
            MissingUrl
        }

        private sealed class PackMember
        {
            public string Identifier;
            public string Name;
            public string Author;
            public string Version;
            public string Url;
            public bool IsDevPack;
        }

        private sealed class ModRowEntry
        {
            public string Identifier;
            public string Name;
            public string Author;
            public string InstalledVersion;
            public string Url;
            public bool IsDevPack;

            public string GameDomain;
            public int NexusModId;

            public string NexusName;
            public string NexusVersion;
            public string NexusStatus;
            public string UpdatedAt;
            public bool LocalIsAhead;

            public List<PackMember> Packs = new List<PackMember>();

            public RowState State;
            public string DetailMessage;
        }
    }
}
