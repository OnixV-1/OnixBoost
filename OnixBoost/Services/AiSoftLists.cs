using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace OnixBoost.Services;

/// <summary>
/// AI browser traffic is owned by media HY2 (mixed+PAC or AI-only TUN).
/// Soft/winws hostlist must NOT include AI domains — that made WinDivert heavier
/// and slowed unrelated TLS when Discord Soft was on.
/// This helper only strips a leftover managed block from older builds.
/// </summary>
public static class AiSoftLists
{
    private const string BeginMark = "# --- OnixBoost AI Soft BEGIN ---";
    private const string EndMark = "# --- OnixBoost AI Soft END ---";
    private static string UserListPath => Path.Combine(AppPaths.ListsDir, "list-general-user.txt");
    private static string BundledAiPath => Path.Combine(AppPaths.ListsDir, "list-ai.txt");

    public static IReadOnlyList<string> BuiltInDomains { get; } = new[]
    {
        "openai.com", "chatgpt.com", "chat.openai.com", "api.openai.com", "auth0.openai.com",
        "cdn.openai.com", "oaiusercontent.com", "oaistatic.com",
        "anthropic.com", "claude.ai", "api.anthropic.com", "console.anthropic.com",
        "gemini.google.com", "bard.google.com", "aistudio.google.com", "ai.google.dev",
        "generativelanguage.googleapis.com", "deepmind.google",
        "x.ai", "grok.x.ai", "grok.com",
        "cursor.com", "cursor.sh", "www.cursor.com", "api2.cursor.sh", "api3.cursor.sh",
        "repo42.cursor.sh", "marketplace.cursorapi.com", "authenticator.cursor.sh",
        "download.todesktop.com",
        "githubcopilot.com", "api.githubcopilot.com", "copilot.microsoft.com",
        "copilot.cloud.microsoft.com", "sydney.bing.com", "edgeservices.bing.com",
        "perplexity.ai", "www.perplexity.ai", "api.perplexity.ai", "pplx.ai",
        "mistral.ai", "chat.mistral.ai", "api.mistral.ai",
        "deepseek.com", "chat.deepseek.com", "api.deepseek.com",
        "qwen.ai", "chat.qwen.ai", "tongyi.aliyun.com",
        "poe.com", "character.ai", "huggingface.co",
        "together.ai", "replicate.com", "fireworks.ai", "openrouter.ai",
        "groq.com", "api.groq.com", "ollama.com", "lmstudio.ai"
    };

    public static void EnsureBundledFile()
    {
        try
        {
            Directory.CreateDirectory(AppPaths.ListsDir);
            if (File.Exists(BundledAiPath) && new FileInfo(BundledAiPath).Length > 40)
                return;
            var lines = new List<string> { "# OnixBoost AI Soft hostlist (reference; not injected into winws)" };
            lines.AddRange(BuiltInDomains);
            File.WriteAllLines(BundledAiPath, lines);
        }
        catch (Exception ex) { Logger.Info("AI list file: " + ex.Message); }
    }

    public static IEnumerable<string> ReadAiDomains()
    {
        EnsureBundledFile();
        if (!File.Exists(BundledAiPath))
            return BuiltInDomains;
        var fromFile = File.ReadAllLines(BundledAiPath)
            .Select(l => l.Trim())
            .Where(l => l.Length > 0 && !l.StartsWith('#'))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        return fromFile.Count > 0 ? fromFile : BuiltInDomains;
    }

    /// <summary>
    /// Strip legacy AI block from Soft list. Never inject — HY2 owns ChatGPT/Claude/….
    /// </summary>
    public static void ApplyWantAi(bool wantAi)
    {
        _ = wantAi;
        try
        {
            EnsureBundledFile();
            Directory.CreateDirectory(AppPaths.ListsDir);
            if (!File.Exists(UserListPath))
                return;

            var existing = File.ReadAllLines(UserListPath).ToList();
            var aiSet = new HashSet<string>(ReadAiDomains(), StringComparer.OrdinalIgnoreCase);
            var cleaned = new List<string>();
            var inBlock = false;
            var changed = false;
            foreach (var line in existing)
            {
                var t = line.Trim();
                if (t.Equals(BeginMark, StringComparison.Ordinal))
                {
                    inBlock = true;
                    changed = true;
                    continue;
                }
                if (t.Equals(EndMark, StringComparison.Ordinal))
                {
                    inBlock = false;
                    changed = true;
                    continue;
                }
                if (inBlock)
                {
                    changed = true;
                    continue;
                }
                if (t.Length > 0 && !t.StartsWith('#') && aiSet.Contains(t))
                {
                    changed = true;
                    continue;
                }
                cleaned.Add(line);
            }

            if (!changed)
                return;

            var tmp = UserListPath + ".tmp";
            File.WriteAllLines(tmp, cleaned);
            File.Move(tmp, UserListPath, overwrite: true);
            Logger.Info("AI Soft hostlist stripped (HY2 owns AI; winws stays lean)");
        }
        catch (Exception ex)
        {
            Logger.Info("AI Soft sync: " + ex.Message);
        }
    }
}
