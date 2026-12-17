using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using DumbTrader.Models;

namespace DumbTrader.Services;

public sealed record GeneratedStrategy(string Code, string Summary);

public interface ICodexStrategyGenerator
{
    Task<GeneratedStrategy> GenerateAsync(Guid id, string prompt, StrategyEvolutionOptions options, CancellationToken token);
}

public sealed class CodexStrategyGenerator(StrategyCandidateRepository repository) : ICodexStrategyGenerator
{
    private readonly SemaphoreSlim _executionGate = new(1, 1);
    private const string ResponseSchema = """
        {"type":"object","properties":{"Code":{"type":"string"},"Summary":{"type":"string"}},
         "required":["Code","Summary"],"additionalProperties":false}
        """;

    public Task<GeneratedStrategy> GenerateAsync(Guid id, string prompt, StrategyEvolutionOptions options, CancellationToken token)
        => ExecuteAsync<GeneratedStrategy>(id, prompt, options, null, ResponseSchema, 65536,
            result => !string.IsNullOrWhiteSpace(result.Code) && result.Code.Length <= 4096
                && !string.IsNullOrWhiteSpace(result.Summary) && result.Summary.Length <= 2000, token);

    internal async Task<T> ExecuteAsync<T>(Guid id, string prompt, StrategyEvolutionOptions options,
        string? effort, string responseSchema, long maxResponseBytes, Func<T, bool> isValid, CancellationToken token,
        Action<string>? responseObserved = null)
        where T : class
    {
        using var queueDeadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        queueDeadline.CancelAfter(TimeSpan.FromSeconds(options.TimeoutSeconds));
        try { await _executionGate.WaitAsync(queueDeadline.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new TimeoutException("Codex 실행 대기 시간이 초과되었습니다.");
        }
        try
        {
            return await ExecuteCoreAsync(id, prompt, options, effort, responseSchema, maxResponseBytes, isValid, token,
                responseObserved).ConfigureAwait(false);
        }
        finally { _executionGate.Release(); }
    }

    private async Task<T> ExecuteCoreAsync<T>(Guid id, string prompt, StrategyEvolutionOptions options,
        string? effort, string responseSchema, long maxResponseBytes, Func<T, bool> isValid, CancellationToken token,
        Action<string>? responseObserved)
        where T : class
    {
        var root = string.IsNullOrWhiteSpace(options.WorkRoot) ? Path.Combine(repository.Root, "jobs") : options.WorkRoot;
        // Keep the environment prefix stable. Parallel calls still own separate schema/response paths.
        var cwd = Directory.CreateDirectory(Path.Combine(Path.GetFullPath(root), "cli")).FullName;
        var work = Directory.CreateDirectory(Path.Combine(Path.GetFullPath(root), id.ToString("N"))).FullName;
        var output = Path.Combine(work, "response.json");
        var schema = Path.Combine(work, "schema.json");
        await File.WriteAllTextAsync(schema, responseSchema, token).ConfigureAwait(false);
        var info = new ProcessStartInfo
        {
            FileName = ResolveExecutable(options.CliPath),
            WorkingDirectory = cwd,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        foreach (var argument in new[] { "exec", "--cd", cwd, "--skip-git-repo-check", "--sandbox", "read-only",
            "--ephemeral", "--ignore-user-config", "--ignore-rules", "--disable", "shell_tool",
            "--disable", "enable_mcp_apps", "-c", "approval_policy=\"never\"", "-c", "web_search=\"disabled\"",
            "--output-schema", schema, "--output-last-message", output, "--json" })
            info.ArgumentList.Add(argument);
        if (!string.IsNullOrWhiteSpace(options.Model))
        {
            info.ArgumentList.Add("--model");
            info.ArgumentList.Add(options.Model);
        }
        if (effort is not null)
        {
            info.ArgumentList.Add("-c");
            info.ArgumentList.Add($"model_reasoning_effort={JsonSerializer.Serialize(effort)}");
        }
        info.ArgumentList.Add("-");

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(options.TimeoutSeconds));
        using var process = new Process { StartInfo = info };
        var clock = Stopwatch.StartNew();
        var outcome = "실행 시작 실패";
        var usage = new CodexUsageReader();
        var started = false;
        int? exitCode = null;
        try
        {
            token.ThrowIfCancellationRequested();
            if (!process.Start()) throw new InvalidOperationException("Codex CLI를 시작하지 못했습니다.");
            started = true;
            var stdout = DrainAsync(process.StandardOutput, deadline.Token, usage);
            var stderr = DrainAsync(process.StandardError, deadline.Token);
            try
            {
                await process.StandardInput.WriteAsync(prompt.AsMemory(), deadline.Token).ConfigureAwait(false);
                process.StandardInput.Close();
                await process.WaitForExitAsync(deadline.Token).ConfigureAwait(false);
                exitCode = process.ExitCode;
                var diagnostic = (await stderr.ConfigureAwait(false)) + (await stdout.ConfigureAwait(false));
                if (exitCode != 0)
                    throw new InvalidOperationException(ClassifyFailure(diagnostic, exitCode.Value));
                var rawResponse = await ReadResponseAsync(output, maxResponseBytes, deadline.Token).ConfigureAwait(false);
                responseObserved?.Invoke(rawResponse);
                var result = JsonSerializer.Deserialize<T>(rawResponse);
                if (result is null || !isValid(result))
                    throw new InvalidOperationException("Codex 응답이 요청한 형식에 맞지 않습니다.");
                outcome = "성공";
                return result;
            }
            finally
            {
                deadline.Cancel();
                await StopProcessAsync(process, stdout, stderr).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            outcome = "시간 초과";
            throw new TimeoutException($"Codex 응답 시간이 초과되었습니다. (제한 {options.TimeoutSeconds}초)");
        }
        catch (OperationCanceledException) { outcome = "취소됨"; throw; }
        catch (JsonException)
        {
            outcome = "잘못된 JSON 응답";
            throw new InvalidOperationException("Codex 응답 JSON을 읽을 수 없습니다.");
        }
        catch (InvalidOperationException ex) { outcome = ex.Message; throw; }
        finally
        {
            clock.Stop();
            if (started)
                repository.CodexUsage.Record(DateTimeOffset.UtcNow, id, options.Model, clock.ElapsedMilliseconds, usage.Tokens);
            var cleanupError = await DeleteResponseAsync(output).ConfigureAwait(false);
            repository.WriteArtifact(id, "codex-run.json", JsonSerializer.Serialize(new
            {
                Outcome = outcome, ExitCode = exitCode, DurationMs = clock.ElapsedMilliseconds,
                Model = options.Model, ReasoningEffort = effort, options.TimeoutSeconds,
                ResponseCleanupError = cleanupError, Usage = usage.Tokens
            }));
        }
    }

    private static async Task StopProcessAsync(Process process, Task stdout, Task stderr)
    {
        // Kill only requests termination. The CLI can still hold response.json after it returns.
        using var grace = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync(grace.Token).ConfigureAwait(false);
            }
        }
        catch (InvalidOperationException) when (process.HasExited) { }
        catch (Exception ex) when (ex is OperationCanceledException or System.ComponentModel.Win32Exception or AggregateException)
        {
            Trace.TraceWarning("Codex CLI 종료 확인 실패: {0}", ex.GetType().Name);
        }
        await Task.WhenAll(stdout, stderr).WaitAsync(grace.Token).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
    }

    internal static async Task<string> ReadResponseAsync(string path, long maxBytes, CancellationToken token)
    {
        try
        {
            using var file = await RetryFileLockAsync(() => File.OpenRead(path), token).ConfigureAwait(false);
            if (file.Length == 0 || file.Length > maxBytes)
                throw new InvalidOperationException("Codex 응답이 비어 있거나 크기 제한을 초과했습니다.");
            using var reader = new StreamReader(file, Encoding.UTF8);
            return await reader.ReadToEndAsync(token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new InvalidOperationException("Codex 응답 파일을 읽을 수 없습니다.", ex);
        }
    }

    private static async Task<int?> DeleteResponseAsync(string path)
    {
        try
        {
            await RetryFileLockAsync(() =>
            {
                File.Delete(path);
                return true;
            }, CancellationToken.None).ConfigureAwait(false);
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A cleanup failure must not replace a valid result, cancellation or the original error.
            return ex.HResult;
        }
    }

    private static async Task<T> RetryFileLockAsync<T>(Func<T> operation, CancellationToken token)
    {
        for (var attempt = 0; ; attempt++)
        {
            token.ThrowIfCancellationRequested();
            try { return operation(); }
            catch (IOException ex) when (attempt < 5 && (ex.HResult & 0xffff) is 32 or 33)
            {
                await Task.Delay(20 << attempt, token).ConfigureAwait(false);
            }
        }
    }

    private static string ResolveExecutable(string configured)
    {
        if (!string.Equals(configured, "codex.exe", StringComparison.OrdinalIgnoreCase))
        {
            if (!Path.IsPathFullyQualified(configured) || !Path.GetExtension(configured).Equals(".exe", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Codex CLI는 실행 파일(.exe)의 전체 경로를 지정하세요.");
            return configured;
        }
        var npm = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "npm",
            "node_modules", "@openai", "codex", "node_modules", "@openai");
        if (Directory.Exists(npm))
        {
            var architecture = System.Runtime.InteropServices.RuntimeInformation.OSArchitecture.ToString().ToLowerInvariant();
            var vendor = Path.Combine(npm, "codex-win32-" + architecture, "vendor");
            if (Directory.Exists(vendor))
            {
                var native = Directory.EnumerateFiles(vendor, "codex.exe", SearchOption.AllDirectories).FirstOrDefault();
                if (native is not null) return native;
            }
        }
        return configured;
    }

    private static async Task<string> DrainAsync(StreamReader reader, CancellationToken token, CodexUsageReader? usage = null)
    {
        var buffer = new char[2048];
        var tail = new StringBuilder();
        int read;
        while ((read = await reader.ReadAsync(buffer.AsMemory(), token).ConfigureAwait(false)) > 0)
        {
            usage?.Append(buffer.AsSpan(0, read));
            tail.Append(buffer, 0, read);
            if (tail.Length > 8192) tail.Remove(0, tail.Length - 8192);
        }
        usage?.CompleteLine();
        return tail.ToString();
    }

    private static string ClassifyFailure(string output, int exitCode)
    {
        var reason = output.Contains("rate_limit_exceeded", StringComparison.OrdinalIgnoreCase)
            || output.Contains("HTTP 429", StringComparison.OrdinalIgnoreCase) ? "Codex 호출 한도를 초과했습니다."
            : output.Contains("401", StringComparison.OrdinalIgnoreCase) || output.Contains("auth", StringComparison.OrdinalIgnoreCase)
            ? "Codex 인증을 확인하세요."
            : output.Contains("reasoning", StringComparison.OrdinalIgnoreCase) ? "선택한 모델의 추론 강도를 확인하세요."
            : output.Contains("model", StringComparison.OrdinalIgnoreCase) ? "계정에서 사용할 수 있는 Codex 모델인지 확인하세요."
            : "Codex CLI 실행에 실패했습니다.";
        return $"{reason} 종료 코드 {exitCode}";
    }
}
