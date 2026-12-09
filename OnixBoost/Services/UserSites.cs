using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace OnixBoost.Services;

/// <summary>User domains for Soft list-general-user.txt (Flowseal-compatible).</summary>
public static class UserSites
{
    private const string Header = "# OnixBoost user sites — one domain per line";
    private const string Placeholder = "domain.example.abc";
    private static readonly Regex DomainRx = new(
        @"^(?=.{3,253}$)([a-z0-9]([a-z0-9\-]{0,61}[a-z0-9])?\.)+([a-z]{2,63}|xn\-\-[a-z0-9\-]{2,59})$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static string FilePath => Path.Combine(AppPaths.ListsDir, "list-general-user.txt");

    public static List<string> Read()
    {
        if (!File.Exists(FilePath)) return new();
        return File.ReadAllLines(FilePath)
            .Select(l => l.Trim())
            .Where(l => l.Length > 0 && !l.StartsWith('#') &&
                        !l.Equals(Placeholder, StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public static string? Normalize(string input)
    {
        if (string.IsNullOrWhiteSpace(input)) return null;
        var s = input.Trim();
        if (s.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
            s.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            if (Uri.TryCreate(s, UriKind.Absolute, out var uri))
                s = uri.Host;
        }
        s = s.Trim().TrimEnd('/');
        if (s.StartsWith("www.", StringComparison.OrdinalIgnoreCase))
            s = s[4..];
        return DomainRx.IsMatch(s) ? s.ToLowerInvariant() : null;
    }

    public static void Save(IEnumerable<string> domains)
    {
        Directory.CreateDirectory(AppPaths.ListsDir);
        var list = domains
            .Select(Normalize)
            .Where(d => d != null)
            .Cast<string>()
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(d => d, StringComparer.Ordinal)
            .ToList();
        if (list.Count == 0) list.Add(Placeholder);
        var lines = new List<string> { Header };
        lines.AddRange(list);
        var tmp = FilePath + ".tmp";
        File.WriteAllLines(tmp, lines);
        File.Move(tmp, FilePath, overwrite: true);
    }

    public static bool Add(string input)
    {
        var d = Normalize(input);
        if (d == null) return false;
        var cur = Read();
        if (cur.Contains(d, StringComparer.OrdinalIgnoreCase)) return true;
        cur.Add(d);
        Save(cur);
        return true;
    }

    public static async Task<(bool Ok, string Detail)> ProbeAsync(string input, CancellationToken ct = default)
    {
        var d = Normalize(input);
        if (d == null) return (false, "не похоже на домен");
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(8) };
            using var req = new HttpRequestMessage(HttpMethod.Head, "https://" + d + "/");
            using var resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
            return ((int)resp.StatusCode < 500, $"{d} → {(int)resp.StatusCode} {resp.StatusCode}");
        }
        catch (Exception ex)
        {
            return (false, d + ": " + ex.Message);
        }
    }
}
