using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEngine.Networking;

namespace ModUpdater
{
    internal sealed class NexusModInfo
    {
        public string GameDomain;
        public int GameId;
        public int ModId;
        public string Name;
        public string Version;
        public string Status;
        public string UpdatedAt;
    }

    internal sealed class NexusMainFileInfo
    {
        public int FileId;
        public string Name;
        public string Version;
        public bool Ambiguous;
    }

    internal sealed class NexusCatalogEntry
    {
        [JsonProperty("id")]
        public int Id;

        [JsonProperty("name")]
        public string Name;

        [JsonProperty("author")]
        public string Author;

        [JsonProperty("uploader")]
        public string Uploader;
    }

    internal sealed class NexusQueryResult
    {
        public readonly Dictionary<string, NexusModInfo> Mods = new Dictionary<string, NexusModInfo>(StringComparer.OrdinalIgnoreCase);
        public string Error;

        public static string Key(string gameDomain, int modId)
        {
            return $"{gameDomain.ToLowerInvariant()}:{modId}";
        }
    }

    // Queries Nexus Mods' public v2 GraphQL API in batches using UnityWebRequest (main-thread safe, Proton friendly).
    internal static class NexusClient
    {
        private const string Endpoint = "https://api.nexusmods.com/v2/graphql";
        private const int BatchSize = 50;
        private const int FileBatchSize = 20;
        private const int CatalogPageSize = 80;
        private const int CatalogBatchPages = 8;
        private const int TimeoutSeconds = 15;
        private const int CatalogTimeoutSeconds = 25;
        private const string UserAgent = "Railroader-ModUpdater/0.2.0";

        public static IEnumerator FetchMods(
            IEnumerable<(string GameDomain, int ModId)> targets,
            Action<NexusQueryResult> onComplete)
        {
            NexusQueryResult result = new NexusQueryResult();

            // Group distinct targets by gameDomain so each batch cleanly maps returned modIds back to their domain.
            var byDomain = targets
                .Distinct()
                .GroupBy(t => t.GameDomain, StringComparer.OrdinalIgnoreCase)
                .ToList();

            foreach (var domainGroup in byDomain)
            {
                string domain = domainGroup.Key.ToLowerInvariant();
                List<int> ids = domainGroup.Select(x => x.ModId).Distinct().ToList();

                for (int offset = 0; offset < ids.Count; offset += BatchSize)
                {
                    List<int> chunk = ids.GetRange(offset, Math.Min(BatchSize, ids.Count - offset));
                    string query = BuildBatchQuery(domain, chunk);
                    string payload = JsonConvert.SerializeObject(new { query });
                    byte[] bodyBytes = Encoding.UTF8.GetBytes(payload);

                    using (UnityWebRequest req = new UnityWebRequest(Endpoint, UnityWebRequest.kHttpVerbPOST))
                    {
                        req.uploadHandler = new UploadHandlerRaw(bodyBytes);
                        req.downloadHandler = new DownloadHandlerBuffer();
                        req.timeout = TimeoutSeconds;
                        req.SetRequestHeader("Content-Type", "application/json");
                        req.SetRequestHeader("Accept", "application/json");
                        req.SetRequestHeader("User-Agent", UserAgent);

                        yield return req.SendWebRequest();

                        if (req.result != UnityWebRequest.Result.Success)
                        {
                            string msg = string.IsNullOrEmpty(req.error)
                                ? $"HTTP {req.responseCode}"
                                : $"{req.error} (HTTP {req.responseCode})";
                            result.Error = "Nexus Mods request failed: " + msg;
                            ModEntry.Log?.Warning("ModUpdater: " + result.Error);
                            onComplete?.Invoke(result);
                            yield break;
                        }

                        string text = req.downloadHandler?.text;
                        if (!TryParseBatchResponse(domain, text, result, out string parseError))
                        {
                            result.Error = parseError;
                            ModEntry.Log?.Warning("ModUpdater: " + parseError);
                            onComplete?.Invoke(result);
                            yield break;
                        }
                    }
                }
            }

            onComplete?.Invoke(result);
        }

        // Looks up the latest MAIN fileId for each updatable mod using batched aliased modFiles queries.
        public static IEnumerator FetchMainFiles(
            List<(string Key, int GameId, int ModId, string ExpectedVersion)> targets,
            Action<Dictionary<string, NexusMainFileInfo>> onComplete)
        {
            var results = new Dictionary<string, NexusMainFileInfo>(StringComparer.OrdinalIgnoreCase);
            if (targets == null || targets.Count == 0)
            {
                onComplete?.Invoke(results);
                yield break;
            }

            for (int offset = 0; offset < targets.Count; offset += FileBatchSize)
            {
                var chunk = targets.GetRange(offset, Math.Min(FileBatchSize, targets.Count - offset));
                StringBuilder sb = new StringBuilder();
                sb.Append("{ ");
                for (int i = 0; i < chunk.Count; i++)
                {
                    var item = chunk[i];
                    sb.Append($"m{i}: modFiles(modId: {item.ModId}, gameId: {item.GameId}) {{ fileId name version category date }} ");
                }
                sb.Append("}");

                string payload = JsonConvert.SerializeObject(new { query = sb.ToString() });
                byte[] bodyBytes = Encoding.UTF8.GetBytes(payload);

                using (UnityWebRequest req = new UnityWebRequest(Endpoint, UnityWebRequest.kHttpVerbPOST))
                {
                    req.uploadHandler = new UploadHandlerRaw(bodyBytes);
                    req.downloadHandler = new DownloadHandlerBuffer();
                    req.timeout = TimeoutSeconds;
                    req.SetRequestHeader("Content-Type", "application/json");
                    req.SetRequestHeader("Accept", "application/json");
                    req.SetRequestHeader("User-Agent", UserAgent);

                    yield return req.SendWebRequest();

                    if (req.result != UnityWebRequest.Result.Success)
                    {
                        ModEntry.Log?.Warning("ModUpdater: modFiles lookup failed: " + (req.error ?? $"HTTP {req.responseCode}"));
                        continue;
                    }

                    ParseMainFilesResponse(req.downloadHandler?.text, chunk, results);
                }
            }

            onComplete?.Invoke(results);
        }

        private static void ParseMainFilesResponse(
            string json,
            List<(string Key, int GameId, int ModId, string ExpectedVersion)> chunk,
            Dictionary<string, NexusMainFileInfo> results)
        {
            if (string.IsNullOrWhiteSpace(json))
                return;

            try
            {
                JObject root = JObject.Parse(json);
                JObject data = root["data"] as JObject;
                if (data == null)
                    return;

                for (int i = 0; i < chunk.Count; i++)
                {
                    JArray files = data[$"m{i}"] as JArray;
                    if (files == null || files.Count == 0)
                        continue;

                    NexusMainFileInfo picked = PickLatestMainFile(files, chunk[i].ExpectedVersion);
                    if (picked != null)
                        results[chunk[i].Key] = picked;
                }
            }
            catch (Exception ex)
            {
                ModEntry.Log?.Warning("ModUpdater: failed to parse modFiles response: " + ex.Message);
            }
        }

        private static NexusMainFileInfo PickLatestMainFile(JArray files, string expectedVersion)
        {
            var mains = new List<(int FileId, string Name, string Version, long Date)>();
            foreach (JToken f in files)
            {
                if (f == null || f.Type == JTokenType.Null)
                    continue;
                string category = f["category"]?.Value<string>();
                if (!string.Equals(category, "MAIN", StringComparison.OrdinalIgnoreCase))
                    continue;

                int fileId = f["fileId"]?.Value<int>() ?? 0;
                if (fileId <= 0)
                    continue;

                mains.Add((
                    fileId,
                    f["name"]?.Value<string>() ?? string.Empty,
                    f["version"]?.Value<string>() ?? string.Empty,
                    f["date"]?.Value<long>() ?? 0L));
            }

            if (mains.Count == 0)
                return null;

            if (mains.Count == 1)
            {
                var only = mains[0];
                return new NexusMainFileInfo { FileId = only.FileId, Name = only.Name, Version = only.Version };
            }

            // Multiple MAIN files (e.g. a Pre-MOW 1.8.2 main file alongside a MOW 2.2.2 main file):
            // prefer MAIN files matching the Nexus header version.
            if (!string.IsNullOrWhiteSpace(expectedVersion))
            {
                var matching = mains
                    .Where(m => VersionComparer.CompareOrder(m.Version, expectedVersion) == 0)
                    .ToList();

                if (matching.Count == 1)
                {
                    var match = matching[0];
                    return new NexusMainFileInfo { FileId = match.FileId, Name = match.Name, Version = match.Version };
                }

                if (matching.Count > 1)
                {
                    // Multiple distinct variants share the exact latest version; don't guess.
                    return new NexusMainFileInfo { Ambiguous = true };
                }
            }

            // No exact version match among multiple MAIN files: fall back to Files tab rather than guessing.
            return new NexusMainFileInfo { Ambiguous = true };
        }

        private static string BuildBatchQuery(string gameDomain, List<int> modIds)
        {
            StringBuilder sb = new StringBuilder();
            sb.Append("{ legacyModsByDomain(ids: [");
            for (int i = 0; i < modIds.Count; i++)
            {
                if (i > 0) sb.Append(", ");
                sb.Append("{ gameDomain: \"");
                sb.Append(EscapeGraphQlString(gameDomain));
                sb.Append("\", modId: ");
                sb.Append(modIds[i]);
                sb.Append(" }");
            }
            sb.Append("], count: ");
            sb.Append(modIds.Count);
            sb.Append(") { nodes { modId gameId name version status updatedAt } } }");
            return sb.ToString();
        }

        private static string EscapeGraphQlString(string s)
        {
            return s.Replace("\\", "\\\\").Replace("\"", "\\\"");
        }

        private static bool TryParseBatchResponse(
            string domain,
            string json,
            NexusQueryResult result,
            out string error)
        {
            error = null;
            if (string.IsNullOrWhiteSpace(json))
            {
                error = "Nexus Mods returned an empty response.";
                return false;
            }

            try
            {
                JObject root = JObject.Parse(json);

                JArray errors = root["errors"] as JArray;
                if (errors != null && errors.Count > 0)
                {
                    string firstMsg = errors[0]?["message"]?.Value<string>() ?? "Unknown GraphQL error";
                    error = "Nexus Mods API error: " + firstMsg;
                    return false;
                }

                JArray nodes = root["data"]?["legacyModsByDomain"]?["nodes"] as JArray;
                if (nodes == null)
                {
                    error = "Unexpected Nexus Mods response format.";
                    return false;
                }

                foreach (JToken node in nodes)
                {
                    if (node == null || node.Type == JTokenType.Null)
                        continue;

                    int modId = node["modId"]?.Value<int>() ?? 0;
                    if (modId <= 0)
                        continue;

                    NexusModInfo info = new NexusModInfo
                    {
                        GameDomain = domain,
                        GameId = node["gameId"]?.Value<int>() ?? 0,
                        ModId = modId,
                        Name = node["name"]?.Value<string>(),
                        Version = node["version"]?.Value<string>(),
                        Status = node["status"]?.Value<string>(),
                        UpdatedAt = node["updatedAt"]?.Value<string>()
                    };
                    result.Mods[NexusQueryResult.Key(domain, modId)] = info;
                }

                return true;
            }
            catch (Exception ex)
            {
                error = "Failed to parse Nexus Mods response: " + ex.Message;
                return false;
            }
        }

        // Fetches the full list of published Railroader mods from Nexus Mods' public v2 GraphQL API
        // (80/page in batched aliased requests of 8 pages each).
        public static IEnumerator FetchRailroaderCatalog(
            Action<int, int> onProgress,
            Action<List<NexusCatalogEntry>, string> onComplete)
        {
            var byId = new Dictionary<int, NexusCatalogEntry>();

            string firstQuery =
                "{ p0: mods(filter: { gameDomainName: [{ value: \"railroader\", op: EQUALS }] }, " +
                $"count: {CatalogPageSize}, offset: 0) {{ totalCount nodes {{ modId name author uploader {{ name }} }} }} }}";

            string firstJson = null;
            string firstError = null;
            yield return PostGraphQl(firstQuery, CatalogTimeoutSeconds, (text, err) =>
            {
                firstJson = text;
                firstError = err;
            });

            if (!string.IsNullOrEmpty(firstError))
            {
                onComplete?.Invoke(null, firstError);
                yield break;
            }

            int totalCount = 0;
            int pageSize = 0;
            try
            {
                JObject root = JObject.Parse(firstJson);
                JObject p0 = root["data"]?["p0"] as JObject;
                if (p0 == null)
                {
                    onComplete?.Invoke(null, "Unexpected catalog response from Nexus Mods.");
                    yield break;
                }

                totalCount = p0["totalCount"]?.Value<int>() ?? 0;
                JArray nodes = p0["nodes"] as JArray;
                pageSize = nodes?.Count ?? 0;
                AddCatalogNodes(nodes, byId);
            }
            catch (Exception ex)
            {
                onComplete?.Invoke(null, "Failed to parse Nexus Mods catalog: " + ex.Message);
                yield break;
            }

            onProgress?.Invoke(byId.Count, totalCount);

            if (pageSize <= 0 || byId.Count >= totalCount)
            {
                onComplete?.Invoke(byId.Values.OrderBy(e => e.Id).ToList(), null);
                yield break;
            }

            int totalPages = (totalCount + pageSize - 1) / pageSize;
            for (int start = 1; start < totalPages; start += CatalogBatchPages)
            {
                int end = Math.Min(start + CatalogBatchPages, totalPages);
                StringBuilder sb = new StringBuilder();
                sb.Append("{ ");
                for (int p = start; p < end; p++)
                {
                    int offset = p * pageSize;
                    sb.Append(
                        $"p{p}: mods(filter: {{ gameDomainName: [{{ value: \"railroader\", op: EQUALS }}] }}, " +
                        $"count: {pageSize}, offset: {offset}) {{ nodes {{ modId name author uploader {{ name }} }} }} ");
                }
                sb.Append("}");

                string batchJson = null;
                string batchError = null;
                yield return PostGraphQl(sb.ToString(), CatalogTimeoutSeconds, (text, err) =>
                {
                    batchJson = text;
                    batchError = err;
                });

                if (!string.IsNullOrEmpty(batchError))
                {
                    onComplete?.Invoke(null, batchError);
                    yield break;
                }

                try
                {
                    JObject root = JObject.Parse(batchJson);
                    JObject data = root["data"] as JObject;
                    if (data != null)
                    {
                        for (int p = start; p < end; p++)
                            AddCatalogNodes(data[$"p{p}"]?["nodes"] as JArray, byId);
                    }
                }
                catch (Exception ex)
                {
                    onComplete?.Invoke(null, "Failed to parse Nexus Mods catalog batch: " + ex.Message);
                    yield break;
                }

                onProgress?.Invoke(byId.Count, totalCount);
            }

            onComplete?.Invoke(byId.Values.OrderBy(e => e.Id).ToList(), null);
        }

        public static IEnumerator FetchText(string url, int timeoutSeconds, Action<string> onComplete)
        {
            using (UnityWebRequest req = UnityWebRequest.Get(url))
            {
                req.timeout = timeoutSeconds;
                req.SetRequestHeader("User-Agent", UserAgent);
                yield return req.SendWebRequest();

                if (req.result == UnityWebRequest.Result.Success)
                    onComplete?.Invoke(req.downloadHandler?.text);
                else
                    onComplete?.Invoke(null);
            }
        }

        private static IEnumerator PostGraphQl(string query, int timeoutSeconds, Action<string, string> onComplete)
        {
            string payload = JsonConvert.SerializeObject(new { query });
            byte[] bodyBytes = Encoding.UTF8.GetBytes(payload);

            using (UnityWebRequest req = new UnityWebRequest(Endpoint, UnityWebRequest.kHttpVerbPOST))
            {
                req.uploadHandler = new UploadHandlerRaw(bodyBytes);
                req.downloadHandler = new DownloadHandlerBuffer();
                req.timeout = timeoutSeconds;
                req.SetRequestHeader("Content-Type", "application/json");
                req.SetRequestHeader("Accept", "application/json");
                req.SetRequestHeader("User-Agent", UserAgent);

                yield return req.SendWebRequest();

                if (req.result != UnityWebRequest.Result.Success)
                {
                    string msg = string.IsNullOrEmpty(req.error)
                        ? $"HTTP {req.responseCode}"
                        : $"{req.error} (HTTP {req.responseCode})";
                    onComplete?.Invoke(null, "Nexus Mods request failed: " + msg);
                    yield break;
                }

                onComplete?.Invoke(req.downloadHandler?.text, null);
            }
        }

        private static void AddCatalogNodes(JArray nodes, Dictionary<int, NexusCatalogEntry> byId)
        {
            if (nodes == null)
                return;

            foreach (JToken node in nodes)
            {
                if (node == null || node.Type == JTokenType.Null)
                    continue;
                int modId = node["modId"]?.Value<int>() ?? 0;
                if (modId <= 0)
                    continue;

                byId[modId] = new NexusCatalogEntry
                {
                    Id = modId,
                    Name = node["name"]?.Value<string>() ?? string.Empty,
                    Author = node["author"]?.Value<string>() ?? string.Empty,
                    Uploader = node["uploader"]?["name"]?.Value<string>() ?? string.Empty
                };
            }
        }
    }
}
