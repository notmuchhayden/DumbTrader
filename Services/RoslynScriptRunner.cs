using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Security.Cryptography;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;
using DumbTrader.Models;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Scripting;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Scripting;

namespace DumbTrader.Services
{
    public class RoslynScriptRunner
    {
        private readonly ScriptOptions _options;
        private readonly ConcurrentDictionary<(Type Globals, string Hash), Lazy<ScriptRunner<object>>> _scriptCache = new();

        public RoslynScriptRunner()
        {
            // 필요한 참조/네임스페이스만 명시적으로 추가 — 보안상 주의
            _options = ScriptOptions.Default
                .AddReferences(
                    typeof(object).Assembly,
                    typeof(System.Linq.Enumerable).Assembly,
                    typeof(Task).Assembly,
                    typeof(ScriptResult).Assembly)
                .AddImports(
                    "System",
                    "System.Linq",
                    "System.Collections.Generic",
                    "System.Threading.Tasks",
                    "DumbTrader.Models");
        }

        public async Task<object?> RunScriptAsync(string code, object? globals = null, TimeSpan? timeout = null, CancellationToken cancellationToken = default)
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

            var globalsType = globals?.GetType() ?? typeof(object);
            var key = (globalsType, ComputeHash(code));

            try
            {
                cts.Token.ThrowIfCancellationRequested();
                // Retain the executable delegate so completed compilations can be collected.
                var runner = _scriptCache.GetOrAdd(key, _ => new Lazy<ScriptRunner<object>>(
                    () => CSharpScript.Create<object>(code, _options, globalsType).CreateDelegate())).Value;
                // A cold Roslyn compilation can exceed the execution budget under load.
                // The caller's cancellation still applies while acquiring the delegate.
                if (timeout.HasValue) cts.CancelAfter(timeout.Value);
                return await runner(globals, cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new TimeoutException("Script execution timed out.");
            }
            catch (CompilationErrorException cex)
            {
                var diag = string.Join(Environment.NewLine, cex.Diagnostics.Select(d => d.ToString()));
                throw new InvalidOperationException("Script compilation failed: " + Environment.NewLine + diag);
            }
        }

        public async Task<object?> RunScriptFromFileAsync(string filePath, object? globals = null, TimeSpan? timeout = null, CancellationToken cancellationToken = default)
        {
            if (!File.Exists(filePath))
                throw new FileNotFoundException("Script file not found", filePath);

            var code = await File.ReadAllTextAsync(filePath, cancellationToken).ConfigureAwait(false);
            return await RunScriptAsync(code, globals, timeout, cancellationToken).ConfigureAwait(false);
        }

        internal IReadOnlyList<string> DiagnoseStrategy(string code, Type globalsType, CancellationToken token)
        {
            var syntax = CSharpSyntaxTree.ParseText(code, new CSharpParseOptions(kind: SourceCodeKind.Script),
                cancellationToken: token).GetCompilationUnitRoot(token);
            var externalReferences = syntax.DescendantTrivia(descendIntoTrivia: true).Select(trivia => trivia.GetStructure())
                .OfType<DirectiveTriviaSyntax>()
                .Where(node => node is ReferenceDirectiveTriviaSyntax or LoadDirectiveTriviaSyntax
                    or LineDirectiveTriviaSyntax or LineSpanDirectiveTriviaSyntax)
                .Select(node =>
                    $"{node.GetLocation().GetLineSpan().StartLinePosition.Line + 1}행 · 외부 참조와 줄 번호 재지정 지시문은 지원하지 않습니다.")
                .ToArray();
            if (externalReferences.Length > 0) return externalReferences;

            var script = CSharpScript.Create<ScriptResult>(code, _options, globalsType);
            var errors = script.Compile(token).Where(item => item.Severity == DiagnosticSeverity.Error)
                .Select(item => item.ToString()).ToList();
            if (!syntax.Members.OfType<GlobalStatementSyntax>().Any(member => member.Statement
                    .DescendantNodesAndSelf(node => node is not (LocalFunctionStatementSyntax or AnonymousFunctionExpressionSyntax))
                    .OfType<ReturnStatementSyntax>().Any(item => item.Expression is not null)))
                errors.Add("주전략의 최상위 실행 경로에서 ScriptResult를 반환해야 합니다.");
            return errors;
        }

        internal static string ComputeHash(string text)
        {
            var bytes = Encoding.UTF8.GetBytes(text);
            using var sha = SHA256.Create();
            var hash = sha.ComputeHash(bytes);
            return Convert.ToHexString(hash);
        }
    }
}

