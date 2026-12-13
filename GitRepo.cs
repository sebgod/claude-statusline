using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Console.Lib;
using Node.Lib.Processes;
using DIR.Lib;
using static Payload;

/// <summary>What the status line reads of a git checkout: status, config and origin/HEAD files, the GitHub web base.</summary>
internal static class GitRepo
{
    /// <summary>Run <c>git --no-optional-locks -C cwd ...</c>; stdout trimmed, or null on failure.</summary>
    internal static string? Git(string cwd, params string[] gitArgs)
    {
        try
        {
            var psi = new ProcessStartInfo("git")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            psi.ArgumentList.Add("--no-optional-locks");
            psi.ArgumentList.Add("-C");
            psi.ArgumentList.Add(cwd);
            foreach (var a in gitArgs) { psi.ArgumentList.Add(a); }
            // Started contained (Node.Lib), as gh is: in a --refresh-pr run this git is then in a kill-on-close job too and ends with its parent.
            using var cp = ContainedProcess.Start(psi, new ProcessLimits { DiesWithParent = true });
            var p = cp.Process;
            string outp = new StreamReader(cp.StandardOutput!, Encoding.UTF8).ReadToEnd();
            new StreamReader(cp.StandardError!, Encoding.UTF8).ReadToEnd();
            p.WaitForExit();
            return p.ExitCode == 0 ? outp.TrimEnd('\r', '\n') : null;
        }
        catch { return null; }
    }

    /// <summary>The git dir that holds the config and the remote refs of the checkout containing <paramref name="dir"/>, found from
    /// files alone, so no git is started. Walks up to the nearest <c>.git</c>: in a main checkout that is the git dir; in a linked
    /// worktree or a submodule it is a file, "gitdir: &lt;path&gt;", naming it. A linked worktree's git dir names the main checkout's
    /// in its <c>commondir</c> file, relative to itself, and that one holds <c>config</c> and <c>refs/remotes</c> (pilot's GitLayout
    /// reads a checkout the same way). Null when the files do not say (GIT_DIR, a half-made repo, an unreadable file): ask git.</summary>
    internal static string? CommonGitDir(string dir)
    {
        try
        {
            for (string? d = Path.GetFullPath(dir); d is not null; d = Path.GetDirectoryName(d))
            {
                string dotGit = Path.Combine(d, ".git");
                string gitDir;
                if (Directory.Exists(dotGit)) { gitDir = dotGit; }
                else if (File.Exists(dotGit))
                {
                    string? line = File.ReadLines(dotGit).FirstOrDefault(l => l.StartsWith("gitdir:", StringComparison.Ordinal));
                    if (line is null) { return null; }
                    gitDir = Path.GetFullPath(line["gitdir:".Length..].Trim(), d);
                }
                else { continue; }
                if (!File.Exists(Path.Combine(gitDir, "HEAD"))) { return null; }
                string commonFile = Path.Combine(gitDir, "commondir");
                string common = File.Exists(commonFile) ? Path.GetFullPath(File.ReadAllText(commonFile).Trim(), gitDir) : gitDir;
                return Directory.Exists(common) ? common : null;
            }
        }
        catch { }
        return null;
    }

    /// <summary>remote.origin.url of the checkout at <paramref name="dir"/>, or null for none. Read from the config file in its
    /// <paramref name="commonGitDir"/> (<see cref="CommonGitDir"/>) when that was found, so it costs no process: a git spawn is the
    /// status line's dominant cost, and this one ran on every repaint. Only when the files did not say is git asked.</summary>
    internal static string? OriginUrl(string dir, string? commonGitDir)
        => commonGitDir is not null ? OriginUrlIn(Path.Combine(commonGitDir, "config"))
            : NullIfEmpty(Git(dir, "config", "--get", "remote.origin.url"));

    /// <summary>remote.origin.url from one git config file, as <c>git config --get</c> gives it (the last when there are several),
    /// or null. Reads what git writes: a <c>[remote "origin"]</c> section (or the old <c>[remote.origin]</c>), a <c>url</c> key (not
    /// <c>pushurl</c>), its value with quotes, escapes and a trailing <c>#</c> or <c>;</c> comment taken off. A url set only through
    /// an <c>[include]</c> is not seen.</summary>
    internal static string? OriginUrlIn(string configPath)
    {
        try { return ParseOriginUrl(File.ReadLines(configPath)); }
        catch { return null; }
    }

    /// <summary>remote.origin.url from the lines of a git config file (what <see cref="OriginUrlIn"/> reads from its file), or null.</summary>
    internal static string? ParseOriginUrl(IEnumerable<string> lines)
    {
        try
        {
            string? url = null;
            bool inOrigin = false;
            foreach (string raw in lines)
            {
                string line = raw.Trim();
                if (line.StartsWith('['))
                {
                    // A section's name is case-insensitive, a quoted subsection's ("origin") is not.
                    int close = line.IndexOf(']');
                    string header = close > 0 ? line[1..close].Trim() : "";
                    inOrigin = (header.Length > 6 && header[..6].Equals("remote", StringComparison.OrdinalIgnoreCase) && header[6..].Trim() == "\"origin\"")
                        || header.Equals("remote.origin", StringComparison.OrdinalIgnoreCase);
                    continue;
                }
                int eq = line.IndexOf('=');
                if (inOrigin && eq > 0 && line[..eq].Trim().Equals("url", StringComparison.OrdinalIgnoreCase)) { url = ConfigValue(line[(eq + 1)..]); }
            }
            return NullIfEmpty(url);
        }
        catch { return null; }
    }

    /// <summary>A git config value as git reads it: <c>"</c> quotes and unquotes, a <c>#</c> or <c>;</c> outside quotes starts a comment,
    /// a backslash escapes the next character (<c>\n</c>, <c>\t</c>, <c>\b</c> as in C), and the ends are trimmed.</summary>
    internal static string ConfigValue(string text)
    {
        var sb = new StringBuilder();
        bool quoted = false;
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (c == '"') { quoted = !quoted; continue; }
            if (!quoted && c is '#' or ';') { break; }
            if (c == '\\' && i + 1 < text.Length) { c = text[++i] switch { 'n' => '\n', 't' => '\t', 'b' => '\b', char e => e }; }
            sb.Append(c);
        }
        return sb.ToString().Trim();
    }

    /// <summary>The remote's default branch, as <c>refs/remotes/origin/HEAD</c> in <paramref name="commonGitDir"/> names it
    /// ("ref: refs/remotes/origin/main" is main), or null when there is none to read: a clone writes it, a remote added by hand has
    /// none until <c>git remote set-head origin --auto</c>. A symbolic ref is never packed, so the loose file is the only place it can
    /// be (a reftable repo has none, and gets null).</summary>
    internal static string? DefaultBranch(string commonGitDir)
    {
        try
        {
            string head = Path.Combine(commonGitDir, "refs", "remotes", "origin", "HEAD");
            return ParseDefaultBranch(File.Exists(head) ? File.ReadAllText(head) : "");
        }
        catch { return null; }
    }

    /// <summary>The default branch the text of <c>refs/remotes/origin/HEAD</c> names ("ref: refs/remotes/origin/main" is main), or null.</summary>
    internal static string? ParseDefaultBranch(string text)
    {
        const string Prefix = "ref: refs/remotes/origin/";
        text = text.Trim();
        return text.StartsWith(Prefix, StringComparison.Ordinal) && text.Length > Prefix.Length ? text[Prefix.Length..] : null;
    }

    /// <summary>Map a git remote URL to its GitHub web base (<c>https://github.com/owner/repo</c>),
    /// or null for a non-GitHub or unparseable remote. Handles the https, <c>git@</c> scp-like,
    /// and <c>ssh://</c> forms and strips a trailing <c>.git</c>.</summary>
    internal static string? GitHubBase(string? remote)
    {
        if (string.IsNullOrEmpty(remote)) { return null; }
        string s = remote.Trim();
        string? path = null;
        foreach (var prefix in new[] { "git@github.com:", "https://github.com/", "ssh://git@github.com/" })
        {
            if (s.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) { path = s[prefix.Length..]; break; }
        }
        if (path is null) { return null; }
        if (path.EndsWith(".git", StringComparison.OrdinalIgnoreCase)) { path = path[..^4]; }
        path = path.TrimEnd('/');
        return path.Length > 0 ? $"https://github.com/{path}" : null;
    }
}
