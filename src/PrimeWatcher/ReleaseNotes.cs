using System;
using System.Linq;
using System.Text.RegularExpressions;

namespace PrimeWatcher;

internal static class ReleaseNotes
{
    public static string Summarize(string? markdown)
    {
        if (string.IsNullOrWhiteSpace(markdown))
            return "";

        var points = markdown.Split('\n')
            .Select(line => line.Trim())
            .Where(line => line.Length > 0 && !line.StartsWith('#') && !line.StartsWith('!')
                && !line.StartsWith("**Full Changelog**", StringComparison.OrdinalIgnoreCase))
            .Select(line => Regex.Replace(line, @"^([-*+]|\d+[.)])\s+", ""))
            .Select(line => Regex.Replace(line, @"\[([^\]]+)\]\([^)]+\)", "$1")
                .Replace("**", "").Replace("`", "").Trim())
            .Where(line => line.Length > 0)
            .Take(3)
            .Select(line => "• " + (line.Length <= 110 ? line : line[..109].TrimEnd() + "…"));
        return string.Join(Environment.NewLine, points);
    }
}
