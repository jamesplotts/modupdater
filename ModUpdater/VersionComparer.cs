using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;

namespace ModUpdater
{
    internal enum VersionCompareOutcome
    {
        UpToDate,
        UpdateAvailable,
        LocalNewer,
        Uncomparable
    }

    internal static class VersionComparer
    {
        private static readonly Regex NexusUrlRegex = new Regex(
            @"^https?://(?:www\.)?nexusmods\.com/(?<domain>[^/?#]+)/mods/(?<id>\d+)(?:[/?#].*)?$",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex VersionCoreRegex = new Regex(
            @"^\s*[vV]?(?<core>\d+(?:\.\d+)*)(?:-(?<pre>[^+]+))?(?:\+.*)?\s*$",
            RegexOptions.Compiled);

        public static bool TryParseNexusUrl(string url, out string gameDomain, out int modId)
        {
            gameDomain = null;
            modId = 0;
            if (string.IsNullOrWhiteSpace(url))
                return false;

            Match m = NexusUrlRegex.Match(url.Trim());
            if (!m.Success)
                return false;

            if (!int.TryParse(m.Groups["id"].Value, out modId) || modId <= 0)
                return false;

            gameDomain = m.Groups["domain"].Value.ToLowerInvariant();
            return true;
        }

        public static string BuildNexusModUrl(string gameDomain, int modId)
        {
            return $"https://www.nexusmods.com/{gameDomain}/mods/{modId}";
        }

        public static string BuildNexusFilesUrl(string gameDomain, int modId)
        {
            return $"https://www.nexusmods.com/{gameDomain}/mods/{modId}?tab=files";
        }

        public static string BuildNexusVortexUrl(string gameDomain, int modId, int fileId)
        {
            return $"https://www.nexusmods.com/{gameDomain}/mods/{modId}?tab=files&file_id={fileId}&nmm=1";
        }

        public static VersionCompareOutcome Compare(string installed, string remote)
        {
            string a = (installed ?? string.Empty).Trim();
            string b = (remote ?? string.Empty).Trim();

            if (string.IsNullOrEmpty(b))
                return VersionCompareOutcome.Uncomparable;

            if (string.Equals(a, b, StringComparison.OrdinalIgnoreCase))
                return VersionCompareOutcome.UpToDate;

            if (TryParse(a, out ParsedVersion pa) && TryParse(b, out ParsedVersion pb))
            {
                int cmp = CompareParsed(pa, pb);
                if (cmp < 0)
                    return VersionCompareOutcome.UpdateAvailable;
                if (cmp > 0)
                    return VersionCompareOutcome.LocalNewer;
                return VersionCompareOutcome.UpToDate;
            }

            // Fallback when an author puts a non-numeric version string on Nexus (e.g. "1.0 Hotfix"):
            // try extracting leading numeric prefix if both start with numbers; otherwise mark uncomparable.
            return VersionCompareOutcome.Uncomparable;
        }

        // Compares two version strings for ordering (positive if a > b, negative if a < b, 0 if equal/uncomparable).
        public static int CompareOrder(string a, string b)
        {
            string sa = (a ?? string.Empty).Trim();
            string sb = (b ?? string.Empty).Trim();

            if (string.Equals(sa, sb, StringComparison.OrdinalIgnoreCase))
                return 0;

            bool paOk = TryParse(sa, out ParsedVersion pa);
            bool pbOk = TryParse(sb, out ParsedVersion pb);
            if (paOk && pbOk)
                return CompareParsed(pa, pb);
            if (paOk)
                return 1;
            if (pbOk)
                return -1;
            return string.Compare(sa, sb, StringComparison.OrdinalIgnoreCase);
        }

        public static string PickHighest(IEnumerable<string> versions)
        {
            string best = string.Empty;
            bool hasBest = false;
            foreach (string v in versions)
            {
                string trimmed = (v ?? string.Empty).Trim();
                if (string.IsNullOrEmpty(trimmed))
                    continue;
                if (!hasBest || CompareOrder(trimmed, best) > 0)
                {
                    best = trimmed;
                    hasBest = true;
                }
            }
            return best;
        }

        private static bool TryParse(string input, out ParsedVersion parsed)
        {
            parsed = default;
            if (string.IsNullOrWhiteSpace(input))
                return false;

            Match m = VersionCoreRegex.Match(input);
            if (!m.Success)
                return false;

            string[] parts = m.Groups["core"].Value.Split('.');
            int[] nums = new int[parts.Length];
            for (int i = 0; i < parts.Length; i++)
            {
                if (!int.TryParse(parts[i], out nums[i]))
                    return false;
            }

            string pre = m.Groups["pre"].Success ? m.Groups["pre"].Value.Trim() : null;
            parsed = new ParsedVersion(nums, string.IsNullOrEmpty(pre) ? null : pre.Split('.'));
            return true;
        }

        private static int CompareParsed(ParsedVersion a, ParsedVersion b)
        {
            int maxLen = Math.Max(a.Numbers.Length, b.Numbers.Length);
            for (int i = 0; i < maxLen; i++)
            {
                int av = i < a.Numbers.Length ? a.Numbers[i] : 0;
                int bv = i < b.Numbers.Length ? b.Numbers[i] : 0;
                if (av != bv)
                    return av.CompareTo(bv);
            }

            // SemVer 2.0: a release without pre-release tag is newer than one with a pre-release tag.
            bool aPre = a.PreRelease != null && a.PreRelease.Length > 0;
            bool bPre = b.PreRelease != null && b.PreRelease.Length > 0;
            if (!aPre && !bPre)
                return 0;
            if (!aPre)
                return 1;
            if (!bPre)
                return -1;

            int minPre = Math.Min(a.PreRelease.Length, b.PreRelease.Length);
            for (int i = 0; i < minPre; i++)
            {
                string sa = a.PreRelease[i];
                string sb = b.PreRelease[i];
                bool aInt = int.TryParse(sa, out int ia);
                bool bInt = int.TryParse(sb, out int ib);
                if (aInt && bInt)
                {
                    if (ia != ib)
                        return ia.CompareTo(ib);
                }
                else
                {
                    int c = string.Compare(sa, sb, StringComparison.OrdinalIgnoreCase);
                    if (c != 0)
                        return c;
                }
            }

            return a.PreRelease.Length.CompareTo(b.PreRelease.Length);
        }

        private readonly struct ParsedVersion
        {
            public readonly int[] Numbers;
            public readonly string[] PreRelease;

            public ParsedVersion(int[] numbers, string[] preRelease)
            {
                Numbers = numbers;
                PreRelease = preRelease;
            }
        }
    }
}
