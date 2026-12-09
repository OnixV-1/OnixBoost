using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace OnixBoost.Services;

/// <summary>
/// Soft (zapret/winws) hostlist for AI sites. When WantAi is on, domains are merged
/// into list-general-user so existing Discord Soft strategies cover GPT/Cursor/Grok/…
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
            var lines = new List<string> { "# OnixBoost AI Soft hostlist" };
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

    /// <summary>Merge or strip AI domains from Soft list-general-user.txt.</summary>
    public static void ApplyWantAi(bool wantAi)
    {
        try
        {
            EnsureBundledFile();
            Directory.CreateDirectory(AppPaths.ListsDir);
            var existing = File.Exists(UserListPath)
                ? File.ReadAllLines(UserListPath).ToList()
                : new List<string> { "# OnixBoost user sites — one domain per line" };

            // Strip previous managed block + any stray AI domains we manage
            var aiSet = new HashSet<string>(ReadAiDomains(), StringComparer.OrdinalIgnoreCase);
            var cleaned = new List<string>();
            var inBlock = false;
            foreach (var line in existing)
            {
                var t = line.Trim();
                if (t.Equals(BeginMark, StringComparison.Ordinal))
                {
                    inBlock = true;
                    continue;
                }
                if (t.Equals(EndMark, StringComparison.Ordinal))
                {
                    inBlock = false;
                    continue;
                }
                if (inBlock) continue;
                if (t.Length > 0 && !t.StartsWith('#') && aiSet.Contains(t))
                    continue;
                cleaned.Add(line);
            }

            if (wantAi)
            {
                cleaned.Add(BeginMark);
                cleaned.Add("# Soft (zapret) for ChatGPT / Claude / Gemini / Grok / Cursor / …");
                foreach (var d in aiSet.OrderBy(x => x, StringComparer.Ordinal))
                    cleaned.Add(d);
                cleaned.Add(EndMark);
            }

            var tmp = UserListPath + ".tmp";
            File.WriteAllLines(tmp, cleaned);
            File.Move(tmp, UserListPath, overwrite: true);
        }
        catch (Exception ex)
        {
            Logger.Info("AI Soft sync: " + ex.Message);
        }
    }
}
