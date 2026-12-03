using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace OpenDeepWiki.Services.Repositories;

/// <summary>Chooses display names only. Page identity is independent of the generated prose.</summary>
internal static class ScanPageTitle
{
    // Even 60 four-byte characters leave room for ".md" in a 255-byte filename.
    private const int MaxLength = 60;
    private static readonly HashSet<string> Generic = new(StringComparer.OrdinalIgnoreCase)
    {
        "overview", "summary", "introduction", "module overview", "documentation", "wiki", "source evidence",
        "scope", "scope and evidence", "responsibilities", "api boundaries", "control flow", "tests", "error handling"
    };

    internal static string ForModule(ScanModule module, IEnumerable<string> otherTitles)
    {
        var root = Portable(module.Root);
        var title = Portable(module.Title);
        if (title.Length == 0) title = root.Length > 0 ? root : "Root";
        return Unique(title, [root], module.Root, otherTitles);
    }

    internal static string Create(string markdown, string moduleTitle, IEnumerable<string> sourcePaths,
        string pagePath, IEnumerable<string> otherTitles)
    {
        var module = Portable(moduleTitle);
        var headings = Headings(markdown)
            .Where(h => !IsGeneric(h.Title) && !h.Title.Equals(module, StringComparison.OrdinalIgnoreCase))
            .OrderBy(h => h.Level)
            // If the page title is missing or generic, prefer sections naming concrete APIs or acronyms.
            .ThenByDescending(h => h.Level > 1 && Regex.IsMatch(h.Title, @"[a-z][A-Z]|[A-Z]{2,}|[A-Za-z]_[A-Za-z]"))
            .Select(h => h.Title)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var paths = sourcePaths.Distinct(StringComparer.Ordinal).ToArray();
        var files = paths.Select(path => Portable(Path.GetFileName(path))).Where(name => name.Length > 0).ToArray();
        var topic = headings.FirstOrDefault() ?? files.FirstOrDefault() ?? (module.Length > 0 ? module : "Wiki");
        return Unique(topic, headings.Skip(1).Concat(files).Concat(paths.Select(Portable)), pagePath, otherTitles);
    }

    private static string Unique(string topic, IEnumerable<string> details, string key, IEnumerable<string> otherTitles)
    {
        var used = otherTitles.ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (!used.Contains(topic)) return topic;
        foreach (var detail in details)
        {
            if (detail.Length == 0 || topic.Equals(detail, StringComparison.OrdinalIgnoreCase)) continue;
            var title = Qualify(topic, detail);
            if (!used.Contains(title)) return title;
        }

        // Identical headings and sources are possible. Never overwrite an existing page.
        for (var salt = 0; ; salt++)
        {
            var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"{key}:{salt}"));
            var title = Qualify(topic, Convert.ToHexString(hash)[..8]);
            if (!used.Contains(title)) return title;
        }
    }

    private static string Qualify(string topic, string detail)
    {
        detail = Limit(detail, MaxLength / 2);
        return Limit(topic, MaxLength - 3 - detail.EnumerateRunes().Count()) + " · " + detail;
    }

    // Common outlines combine these terms, e.g. “职责与范围” or “范围与证据边界”.
    private static bool IsGeneric(string title) =>
        Generic.Contains(title) || !Regex.Replace(title,
            @"概述|简介|概览|介绍|总结|目录|技术|文档|源码|模块|本页|本批|分析|职责|范围|证据|边界|说明|主要|关键|核心|接口|API|调用链|数据流|控制流|异常|错误|处理|测试|与|及|和",
            "").Any(char.IsLetter);

    private static IEnumerable<(int Level, string Title)> Headings(string markdown)
    {
        using var reader = new StringReader(markdown);
        string? fence = null;
        while (reader.ReadLine() is { } line)
        {
            if (line.StartsWith("    ", StringComparison.Ordinal) || line.StartsWith('\t')) continue;
            line = line.Trim();
            if (fence is not null)
            {
                if (line.StartsWith(fence, StringComparison.Ordinal) && line.Trim(fence[0]).Length == 0)
                    fence = null;
                continue;
            }
            if (line.StartsWith("~~~", StringComparison.Ordinal) || line.StartsWith("```", StringComparison.Ordinal))
            {
                fence = line[..(line.Length - line.TrimStart(line[0]).Length)];
                continue;
            }
            var level = line.Length - line.TrimStart('#').Length;
            if (level is < 1 or > 6 || level == line.Length || !char.IsWhiteSpace(line[level])) continue;
            var heading = Regex.Replace(line[level..].Trim(), @"\s+#+$", "");
            heading = Regex.Replace(heading, @"\[([^\[\]]+)\]\([^)]*\)", "$1");
            heading = heading.Replace("`", "").Replace("**", "").Trim('*', '_');
            heading = Regex.Replace(heading, @"^\d+[.、](?!\d)\s*|\s*·\s*\d+$", "");
            heading = Regex.Replace(heading, @"[\s·:：\-（(]*(?:第\s*\d+\s*[批页]|(?:page|batch)\s+\d+)[)）]?$",
                "", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            heading = Portable(heading);
            if (heading.Any(char.IsLetter)) yield return (level, heading);
        }
    }

    // Normalize here, before storage, so the website, ZIP entry and index share one name
    // even when a Linux server exports a ZIP to a Windows client.
    private static string Portable(string value)
    {
        var result = Regex.Replace(value.Normalize(), @"[\s\p{Cc}\p{Cf}]+", " ").Trim()
            .Replace('/', '／').Replace('\\', '＼').Replace(':', '：').Replace('*', '＊')
            .Replace('?', '？').Replace('"', '＂').Replace('<', '＜').Replace('>', '＞').Replace('|', '｜');
        result = Limit(result, MaxLength);
        if (Regex.IsMatch(result, @"^(CON|PRN|AUX|NUL|COM[0-9¹²³]|LPT[0-9¹²³]) *(?:\.|$)",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
            result = Limit("_" + result, MaxLength);
        return result;
    }

    private static string Limit(string value, int length)
    {
        var end = value.EnumerateRunes().Take(length).Sum(rune => rune.Utf16SequenceLength);
        return value[..end].TrimEnd('.', ' ');
    }
}
