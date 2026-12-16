using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Weirdo.Core;
using Weirdo.Core.Services;

internal static class NativeLauncherTests
{
    public static async Task RunAsync(Action<bool, string> check, string fixtureRoot)
    {
        var testExecutable = Path.Combine(AppContext.BaseDirectory, "Weirdo.Services.Tests.exe");
        if (!File.Exists(testExecutable)) throw new FileNotFoundException("The real native launcher fixture apphost is missing.", testExecutable);
        const string argument = "参数 with spaces & $literal";
        const string environmentValue = "环境 value with spaces & = literal";
        var originalEnvironment = Environment.GetEnvironmentVariable("WEIRDO_NATIVE_FIXTURE_ENV");
        var nativeCommand = CommandResolver.QuoteWindows(testExecutable) + " --native-launch-fixture --model fixture/model " + CommandResolver.QuoteWindows(argument);
        var powershell = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "WindowsPowerShell", "v1.0", "powershell.exe");
        const string expression = "[Console]::Write(('explicit-' + 'shell')); exit 23";
        var powershellCommand = CommandResolver.QuoteWindows(powershell) + " -NoLogo -NoProfile -NonInteractive -Command " + CommandResolver.QuoteWindows(expression);
        var catalog = new AgentCatalog(Path.Combine(fixtureRoot, "native-launcher"));
        catalog.Save([
            new AgentProfile { Id = "native-fixture", Name = "Native fixture", Command = nativeCommand, Kind = "claude", Env = new() { ["WEIRDO_NATIVE_FIXTURE_ENV"] = environmentValue } },
            new AgentProfile { Id = "powershell-fixture", Name = "Explicit PowerShell", Command = powershellCommand, Kind = "custom" }
        ]);
        var nativeId = Guid.NewGuid().ToString();
        var launch = catalog.Resolve(new() { Cwd = fixtureRoot, AgentId = "native-fixture", NativeSessionId = nativeId });
        check(launch.CommandLine.StartsWith(CommandResolver.QuoteWindows(testExecutable) + " --native-launch-fixture", StringComparison.Ordinal)
            && launch.CommandLine.EndsWith("--resume " + nativeId, StringComparison.Ordinal),
            "EXE arguments and exact native resume ID produce a direct Windows command line");
        var result = await RunAsync(launch);
        check(result.ExitCode == 17 && result.Error.Length == 0, "direct native EXE preserves its real exit code");
        using (var document = JsonDocument.Parse(result.Output))
        {
            var payload = document.RootElement;
            var actualArguments = payload.GetProperty("arguments").EnumerateArray().Select(item => item.GetString()).ToArray();
            check(actualArguments.SequenceEqual(new[] { argument, "--model", "fixture/model", "--resume", nativeId }),
                "native EXE receives model arguments Unicode spaces and shell metacharacters literally");
            check(payload.GetProperty("environment").GetString() == environmentValue && Environment.GetEnvironmentVariable("WEIRDO_NATIVE_FIXTURE_ENV") == originalEnvironment,
                "native EXE receives Unicode environment while the parent keeps its existing value");
            check(string.Equals(payload.GetProperty("executable").GetString(), testExecutable, StringComparison.OrdinalIgnoreCase),
                "native launch runs the resolved executable directly");
        }
        var shellLaunch = catalog.Resolve(new() { Cwd = fixtureRoot, AgentId = "powershell-fixture" });
        check(shellLaunch.CommandLine == powershellCommand, "explicit PowerShell command keeps its requested arguments");
        var shellResult = await RunAsync(shellLaunch);
        check(shellResult.ExitCode == 23 && shellResult.Output == "explicit-shell" && shellResult.Error.Length == 0,
            "explicit PowerShell Command still evaluates shell expressions");
        await TaskArgumentsAsync(check, fixtureRoot, testExecutable);
    }

    private static async Task TaskArgumentsAsync(Action<bool, string> check, string root, string executable)
    {
        const string prompt = "--help 中文 \"引号\" & echo %PATH% | < > ! ^ $(whoami)\r\n第二行 '🌏' \"尾部\"\\";
        var fixture = CommandResolver.QuoteWindows(executable) + " --native-launch-fixture";
        var shimDirectory = Path.Combine(root, "npm 工具 & scripts");
        var package = Directory.CreateDirectory(Path.Combine(shimDirectory, "node_modules", "@google", "gemini-cli", "bundle"));
        var shim = Path.Combine(shimDirectory, "gemini.cmd");
        File.WriteAllText(shim, "@echo off\r\nexit /b 99\r\n\"%_prog%\" \"%dp0%\\node_modules\\@google\\gemini-cli\\bundle\\gemini.js\" %*\r\n");
        File.WriteAllText(Path.Combine(package.FullName, "gemini.js"), "process.stdout.write(JSON.stringify(process.argv.slice(2)))");
        var script = Path.Combine(shimDirectory, "unknown.cmd");
        File.WriteAllText(script, "@echo %*\r\n");
        var catalog = new AgentCatalog(Path.Combine(root, "task-launcher"));
        catalog.Save([
            new() { Id = "claude", Name = "Claude fixture", Command = fixture, Kind = "claude", Model = "test/model" },
            new() { Id = "codex", Name = "Codex fixture", Command = fixture + " --no-daemon", Kind = "codex" },
            new() { Id = "gemini", Name = "Gemini fixture", Command = CommandResolver.QuoteWindows(shim), Kind = "gemini" },
            new() { Id = "custom", Name = "Custom", Command = fixture, Kind = "custom" },
            new() { Id = "script", Name = "Script", Command = CommandResolver.QuoteWindows(script), Kind = "claude" },
            new() { Id = "cmd", Name = "Shell wrapper", Command = "cmd.exe /c claude", Kind = "claude" },
            new() { Id = "continue", Name = "Existing session", Command = fixture + " \"--continue\"", Kind = "claude" }
        ]);
        foreach (var kind in new[] { "claude", "codex", "gemini" })
        {
            var request = new SessionRequest { AgentId = kind, Cwd = root };
            var launch = catalog.Resolve(request, prompt);
            var result = await RunAsync(launch);
            using var document = JsonDocument.Parse(result.Output);
            var actual = kind == "gemini" ? document.RootElement : document.RootElement.GetProperty("arguments");
            string?[] expected = kind switch
            {
                "claude" => ["--model", "test/model", "--session-id", launch.NativeSessionId, "--", prompt],
                "codex" => ["--no-daemon", "--", prompt],
                _ => ["--session-id", launch.NativeSessionId, "--prompt-interactive=" + prompt]
            };
            check(actual.EnumerateArray().Select(arg => arg.GetString()).SequenceEqual(expected),
                $"{kind} interactive task receives the literal multiline prompt in one argument");
            var resume = catalog.Resolve(request with { NativeSessionId = launch.NativeSessionId ?? Guid.NewGuid().ToString() });
            check(!resume.CommandLine.Contains("第二行") && resume.CommandLine.Contains("resume"),
                $"{kind} resume does not resubmit the initial prompt");
        }
        foreach (var id in new[] { "shell", "custom", "script", "cmd", "continue" })
        {
            try { catalog.Resolve(new() { AgentId = id, Cwd = root }, prompt); }
            catch (ArgumentException) { check(true, $"{id} cannot receive an automatic task prompt"); continue; }
            throw new Exception($"Unexpected prompt delivery through {id}");
        }
    }

    private static async Task<(int ExitCode, string Output, string Error)> RunAsync(LaunchSpec launch)
    {
        var (executable, arguments) = CommandResolver.SplitCommand(launch.CommandLine);
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo(executable, arguments)
            {
                WorkingDirectory = launch.Cwd,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            }
        };
        foreach (var (name, value) in launch.Environment) process.StartInfo.Environment[name] = value;
        process.Start();
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        try { await process.WaitForExitAsync(timeout.Token); }
        catch { if (!process.HasExited) process.Kill(entireProcessTree: true); throw; }
        return (process.ExitCode, await output, await error);
    }
}
