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
        public int ModId;
        public string Name;
        public string Version;
        public string Status;
        public string UpdatedAt;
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
        private const int TimeoutSeconds = 15;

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
                        req.SetRequestHeader("User-Agent", "Railroader-ModUpdater/0.1.1");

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
            sb.Append(") { nodes { modId name version status updatedAt } } }");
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
    }
}
