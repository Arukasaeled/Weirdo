using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Xml;
using Microsoft.Win32.SafeHandles;
using Weirdo.Core;
using Weirdo.Core.Services;

namespace Weirdo.BrokerHost;

internal static class TaskReview
{
    private const int MaxFiles = 40, MaxEntries = 3000, MaxDepth = 5, MaxText = 32 * 1024;
    private static readonly HashSet<string> Skip = new(StringComparer.OrdinalIgnoreCase)
    {
        "node_modules", "vendor", "obj", "bin", "target", "__pycache__", "venv", "coverage",
        "packages", "AppData", "System Volume Information", "Windows", "Program Files", "Program Files (x86)",
        "EBWebView", "User Data", "Cache", "sessions.json", "agents.json", "ui.json"
    };
    private static readonly HashSet<string> Text = new(StringComparer.OrdinalIgnoreCase)
    {
        ".txt", ".md", ".mdx", ".csv", ".tsv", ".json", ".xml", ".yaml", ".yml", ".toml", ".sql",
        ".html", ".css", ".scss", ".vue", ".svelte", ".js", ".jsx", ".ts", ".tsx", ".py", ".rs",
        ".cs", ".go", ".java", ".kt", ".c", ".h", ".cpp", ".hpp", ".rb", ".php", ".sh", ".ps1"
    };
    private static readonly HashSet<string> Documents = new(StringComparer.OrdinalIgnoreCase)
    {
        ".pdf", ".docx", ".pptx", ".xlsx", ".png", ".jpg", ".jpeg", ".webp", ".gif", ".svg", ".zip", ".mp4", ".wav", ".mp3"
    };
    private const RegexOptions MatchOptions = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking;
    private static readonly Regex PrivateName = new(
        @"(^|[._-])(env|keys?|auth|tokens?|cookies?|id_rsa|id_ed25519|appsettings|settings|config)([._-]|$)|secret|credential|password|private[-_]?key|api[-_]?key|passwd", MatchOptions);
    private static readonly Regex PrivateText = new(
        """-----BEGIN [^-]*PRIVATE KEY|(?:password|passwd|secret|api[-_]?key|access[-_]?key|token|authorization|cookie|connectionstring)["'\s]*[:=]\s*\S|bearer\s+\S+|://[^/\s]+:[^/\s]+@|(?:sk-|gh[pousr]_|github_pat_|AKIA)[\w-]{12,}""", MatchOptions);
    private static readonly UTF8Encoding Utf8 = new(false, true);

    private sealed record Candidate(FileInfo File, string Path, string Kind)
    {
        public string Modified => File.LastWriteTimeUtc.ToString("O");
    }

    public static async Task<JsonObject> ReadAsync(SessionInfo session, JsonElement payload = default)
    {
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(session.Cwd));
        var directory = new DirectoryInfo(root);
        if (!Path.IsPathFullyQualified(session.Cwd) || root.StartsWith(@"\\") || directory.Parent is null ||
            new DriveInfo(root).DriveType == DriveType.Network ||
            root.Equals(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), StringComparison.OrdinalIgnoreCase) ||
            session.StartedAt == default)
            throw new InvalidOperationException("请在具体的本地任务目录中查看成果。");
        for (var parent = directory; parent != null; parent = parent.Parent)
            if (!parent.Exists || parent.Attributes.HasFlag(FileAttributes.ReparsePoint) ||
                parent.Name.ToLowerInvariant() is ".git" or ".ssh" or ".aws" or ".gnupg" or ".kube" or "ebwebview")
                throw new InvalidOperationException("任务目录不可访问、包含链接或属于受保护目录。");

        // Re-select from the same bounded list. A client-supplied path never reaches the filesystem or Git.
        var files = Recent(directory, session.StartedAt.UtcDateTime, out var partial);
        var marker = Path.Combine(root, ".git");
        var git = (Directory.Exists(marker) || File.Exists(marker)) && !File.GetAttributes(marker).HasFlag(FileAttributes.ReparsePoint);
        if (payload.ValueKind != JsonValueKind.Object || !payload.TryGetProperty("path", out var path))
        {
            var items = new JsonArray();
            foreach (var entry in files)
                items.Add((JsonNode)new JsonObject
                {
                    ["path"] = entry.Path, ["bytes"] = entry.File.Length, ["modified"] = entry.Modified, ["kind"] = entry.Kind
                });
            return new JsonObject { ["cwd"] = root, ["files"] = items, ["partial"] = partial, ["git"] = git };
        }

        var item = files.Find(entry => entry.Path == path.GetString());
        if (item == null || item.Kind == "file" || payload.GetProperty("cwd").GetString() != root ||
            payload.GetProperty("modified").GetString() != item.Modified)
            throw new InvalidOperationException("文件不可预览或已发生变化，请刷新列表。");

        var diff = payload.TryGetProperty("diff", out var flag) && flag.GetBoolean();
        try
        {
            var report = item.Kind == "report";
            if (report && item.File.Length > 512 * 1024) throw new InvalidOperationException("仅解析不超过 512 KiB 的测试报告。");
            var truncated = item.File.Length > MaxText;
            var bytes = new byte[report ? item.File.Length : Math.Min(item.File.Length, MaxText)];
            using (var stream = item.File.Open(FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                VerifyHandle(stream.SafeFileHandle, item.File.FullName);
                stream.ReadExactly(bytes);
                if (File.GetLastWriteTimeUtc(stream.SafeFileHandle) != item.File.LastWriteTimeUtc || stream.Length != item.File.Length)
                    throw new InvalidOperationException("文件已更新，请刷新列表。");
            }
            if (report) return Report(new MemoryStream(bytes));
            var text = Decode(bytes, truncated);
            if (!diff) return new JsonObject { ["text"] = text, ["truncated"] = truncated };
            if (!git) throw new InvalidOperationException("当前任务目录不是 Git 仓库根目录。");
            if (truncated) throw new InvalidOperationException("只对不超过 32 KiB 的文本提供完整对比。");
            var original = await HeadAsync(root, item.Path);
            return new JsonObject { ["text"] = Difference(original, text) };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception)
        {
            throw new InvalidOperationException("无法读取该文件或 Git 版本，请确认文件可用后刷新。");
        }
    }

    private static List<Candidate> Recent(DirectoryInfo root, DateTime since, out bool partial)
    {
        var folders = new Queue<(DirectoryInfo Folder, int Depth)>();
        folders.Enqueue((root, 0));
        var found = new List<Candidate>();
        var until = DateTime.UtcNow;
        var remaining = MaxEntries;
        partial = false;
        while (remaining > 0 && folders.TryDequeue(out var next))
        {
            try
            {
                foreach (var entry in next.Folder.EnumerateFileSystemInfos())
                {
                    if (--remaining < 0) break;
                    if ((entry.Attributes & (FileAttributes.Hidden | FileAttributes.System | FileAttributes.ReparsePoint | FileAttributes.Offline)) != 0 ||
                        entry.Name.StartsWith('.') || PrivateName.IsMatch(entry.Name) || Skip.Contains(entry.Name)) continue;
                    if (entry is DirectoryInfo child)
                    {
                        if (next.Depth < MaxDepth) folders.Enqueue((child, next.Depth + 1));
                        else partial = true;
                        continue;
                    }
                    if (entry is not FileInfo file || file.LastWriteTimeUtc < since || file.LastWriteTimeUtc > until) continue;
                    var ext = file.Extension.ToLowerInvariant();
                    var report = ext == ".trx" || (ext == ".xml" && (file.Name.Contains("junit", StringComparison.OrdinalIgnoreCase) ||
                        file.Name.StartsWith("test", StringComparison.OrdinalIgnoreCase)));
                    var kind = report ? "report" : Text.Contains(ext) ? "text" : Documents.Contains(ext) ? "file" : null;
                    if (kind != null) found.Add(new(file, Path.GetRelativePath(root.FullName, file.FullName).Replace('\\', '/'), kind));
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { partial = true; }
        }
        partial |= remaining <= 0 || found.Count > MaxFiles;
        return found.OrderByDescending(x => x.File.LastWriteTimeUtc).ThenBy(x => x.Path, StringComparer.Ordinal).Take(MaxFiles).ToList();
    }

    // Check the opened file, including hard links and path swaps between enumeration and open.
    [StructLayout(LayoutKind.Explicit, Size = 24)]
    private struct FileStandardInfo { [FieldOffset(16)] public uint NumberOfLinks; }
    [DllImport("kernel32.dll")]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle file, int infoClass, out FileStandardInfo info, uint size);
    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern unsafe uint GetFinalPathNameByHandleW(SafeFileHandle file, char* path, uint length, uint flags);

    private static unsafe void VerifyHandle(SafeFileHandle handle, string expected)
    {
        char* path = stackalloc char[1024];
        var length = GetFinalPathNameByHandleW(handle, path, 1024, 0);
        if (length is 0 or >= 1024 || !new string(path, 0, (int)length).Equals(@"\\?\" + expected, StringComparison.OrdinalIgnoreCase) ||
            !GetFileInformationByHandleEx(handle, 1, out var info, (uint)sizeof(FileStandardInfo)) || info.NumberOfLinks != 1)
            throw new InvalidOperationException("无法确认文件位置或文件含有链接，已停止预览。");
    }

    private static string Decode(ReadOnlySpan<byte> bytes, bool truncated)
    {
        try
        {
            var chars = new char[bytes.Length];
            var text = new string(chars, 0, Utf8.GetDecoder().GetChars(bytes, chars, !truncated));
            if (text.Any(c => char.IsControl(c) && c is not ('\r' or '\n' or '\t')) || PrivateText.IsMatch(text))
                throw new InvalidOperationException("内容可能包含敏感信息或非文本数据，已隐藏。");
            return text;
        }
        catch (DecoderFallbackException) { throw new InvalidOperationException("仅支持 UTF-8 文本预览。"); }
    }

    private static JsonObject Report(Stream stream)
    {
        using var reader = XmlReader.Create(stream, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
        var counts = new JsonObject();
        try
        {
            reader.MoveToContent();
            var trx = reader.LocalName == "TestRun";
            var junit = reader.LocalName is "testsuite" or "testsuites";
            var summary = false;
            do
            {
                if (reader.Depth == 1) summary = reader.NodeType == XmlNodeType.Element && reader.LocalName == "ResultSummary";
                if (reader.NodeType != XmlNodeType.Element) continue;
                if (junit && reader.Depth == 0)
                {
                    Count("tests", "total"); Count("failures", "failed"); Count("errors", "errors"); Count("skipped", "skipped");
                }
                if (trx && summary && reader.Depth == 2 && reader.LocalName == "Counters")
                {
                    Count("total", "total"); Count("passed", "passed"); Count("failed", "failed");
                    Count("error", "errors"); Count("notExecuted", "notExecuted");
                }
            } while (reader.Read());
            if (counts.ContainsKey("total"))
                return new JsonObject { ["format"] = trx ? "TRX" : "JUnit", ["counts"] = counts };
        }
        catch (XmlException) { throw new InvalidOperationException("报告 XML 无效或包含不支持的声明。"); }
        throw new InvalidOperationException("未找到 JUnit 或 TRX 报告的汇总计数。");

        void Count(string name, string key)
        {
            if (int.TryParse(reader.GetAttribute(name), out var count) && count >= 0) counts[key] = count;
        }
    }

    // Read one raw blob instead of letting a worktree diff invoke clean filters or external drivers.
    private static async Task<string> HeadAsync(string root, string path)
    {
        var git = CommandResolver.FindExecutable("git.exe");
        if (git == null || !Path.IsPathFullyQualified(git) || git.StartsWith(root + "\\", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("未找到可用的本机 Git。");
        var start = new ProcessStartInfo(git)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
            WorkingDirectory = Path.GetDirectoryName(git)!
        };
        foreach (var key in start.Environment.Keys.Where(k => k.StartsWith("GIT_", StringComparison.OrdinalIgnoreCase)).ToArray())
            start.Environment.Remove(key);
        start.Environment["GIT_TERMINAL_PROMPT"] = "0";
        start.Environment["GIT_ALLOW_PROTOCOL"] = "";
        foreach (var arg in new[] { "--no-pager", "--no-optional-locks", "--no-lazy-fetch", "--no-replace-objects",
            "-c", "core.fsmonitor=false", "-C", root, "--git-dir=.git", "cat-file", "blob", "HEAD:./" + path })
            start.ArgumentList.Add(arg);

        using var process = Process.Start(start) ?? throw new InvalidOperationException("无法启动 Git。");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        try
        {
            var drain = process.StandardError.BaseStream.CopyToAsync(Stream.Null, timeout.Token);
            var buffer = new byte[MaxText + 1];
            var length = await process.StandardOutput.BaseStream.ReadAtLeastAsync(buffer, buffer.Length, false, timeout.Token)
                .AsTask().WaitAsync(timeout.Token);
            if (length > MaxText) throw new InvalidOperationException("HEAD 版本超过 32 KiB，无法完整对比。");
            await Task.WhenAll(drain, process.WaitForExitAsync(timeout.Token));
            if (process.ExitCode != 0)
                throw new InvalidOperationException("无法读取 Git HEAD 中的对应版本。文件可能尚未提交。");
            return Decode(buffer.AsSpan(0, length), false);
        }
        catch (OperationCanceledException) { throw new InvalidOperationException("读取 Git 版本超时。"); }
        finally { if (!process.HasExited) process.Kill(); }
    }

    // Exact line comparison for small files. Keep two surrounding lines per change.
    private static string Difference(string original, string current)
    {
        var a = original.ReplaceLineEndings("\n").Split('\n');
        var b = current.ReplaceLineEndings("\n").Split('\n');
        if (a.SequenceEqual(b)) return "";
        if (a.Length > 1024 || b.Length > 1024) throw new InvalidOperationException("仅对比不超过 1,024 行的文本。");
        var lengths = new ushort[a.Length + 1, b.Length + 1];
        for (var i = a.Length - 1; i >= 0; i--)
            for (var j = b.Length - 1; j >= 0; j--)
                lengths[i, j] = a[i] == b[j] ? (ushort)(lengths[i + 1, j + 1] + 1) : Math.Max(lengths[i + 1, j], lengths[i, j + 1]);

        var lines = new List<string>();
        int x = 0, y = 0;
        while (x < a.Length || y < b.Length)
        {
            if (x < a.Length && y < b.Length && a[x] == b[y]) { lines.Add(" " + a[x++]); y++; }
            else if (y == b.Length || (x < a.Length && lengths[x + 1, y] >= lengths[x, y + 1])) lines.Add("-" + a[x++]);
            else lines.Add("+" + b[y++]);
        }
        var result = new StringBuilder();
        var last = -1;
        for (var i = 0; i < lines.Count; i++)
        {
            if (lines[i][0] == ' ') continue;
            var start = Math.Max(last + 1, i - 2);
            if (start > last + 1) result.AppendLine("…");
            for (var j = start; j <= Math.Min(i + 2, lines.Count - 1); j++)
            {
                result.AppendLine(lines[j]);
                last = j;
            }
        }
        return result.ToString();
    }
}
