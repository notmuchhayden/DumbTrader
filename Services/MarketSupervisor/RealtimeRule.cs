using System.IO;
using DumbTrader.Models;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace DumbTrader.Services;

/// <summary>Compile a single side-effect-free expression before admitting a strategy to a watch.</summary>
internal sealed class RealtimeRule
{
    private static readonly Dictionary<string, RealtimeRule> Cache = new();
    private static readonly HashSet<string> Fields = typeof(RealtimeSignalInput).GetProperties()
        .Select(p=>p.Name).ToHashSet(StringComparer.Ordinal);
    private static readonly RoslynScriptRunner Scripts = new();
    internal string Source { get; }
    internal string Hash { get; }
    internal Func<RealtimeSignalInput,int> Evaluate { get; }

    private RealtimeRule(string source,string hash,Func<RealtimeSignalInput,int> evaluate)
    {
        Source = source;
        Hash = hash;
        Evaluate = evaluate;
    }

    internal static RealtimeRule Compile(string source)
    {
        if (string.IsNullOrWhiteSpace(source) || source.Length > 4096)
            throw new InvalidDataException("단타 스크립트 길이를 확인하세요.");
        var hash = RoslynScriptRunner.ComputeHash(source);
        lock (Cache)
        {
            if (Cache.TryGetValue(hash,out var existing)) return existing;
            // Dynamically loaded assemblies stay in the process. Bound the number of distinct revisions.
            if (Cache.Count >= 32) throw new InvalidDataException("단타 스크립트 버전 한도 도달 · 앱 재시작 필요");
            var tree = SyntaxFactory.ParseCompilationUnit(source,options:new CSharpParseOptions(kind:SourceCodeKind.Script));
            if (tree.ContainsDiagnostics || tree.ContainsDirectives || tree.Usings.Count != 0 ||
                tree.Members is not [GlobalStatementSyntax { Statement: ReturnStatementSyntax { Expression: { } expr }}] ||
                expr.DescendantNodesAndSelf().Count() > 160 || !Allowed(expr))
                throw new InvalidDataException("단타 스크립트는 s 지표와 숫자를 비교하여 방향을 반환하는 식 하나만 허용합니다.");
            // No per-tick Roslyn invocation, task, hashing, file I/O or access to account/order services.
            var code = "return new Func<RealtimeSignalInput,int>(s => " + expr.WithoutTrivia().NormalizeWhitespace() + ");";
            var run = Scripts.RunScriptAsync(code,new object()).GetAwaiter().GetResult();
            var compiled = new RealtimeRule(source,hash,(Func<RealtimeSignalInput,int>)run!);
            Cache.Add(hash,compiled);
            return compiled;
        }
    }

    private static bool Allowed(ExpressionSyntax expr) => expr switch
    {
        LiteralExpressionSyntax l => l.Token.Value is int or long or decimal,
        MemberAccessExpressionSyntax { Expression: IdentifierNameSyntax target, Name: IdentifierNameSyntax name }
            => target.Identifier.Text == "s" && Fields.Contains(name.Identifier.Text),
        ParenthesizedExpressionSyntax p => Allowed(p.Expression),
        PrefixUnaryExpressionSyntax u => u.OperatorToken.Text is "-" or "!" && Allowed(u.Operand),
        ConditionalExpressionSyntax c => Allowed(c.Condition) && Allowed(c.WhenTrue) && Allowed(c.WhenFalse),
        BinaryExpressionSyntax b => b.OperatorToken.Text is ">" or ">=" or "<" or "<=" or "==" or "!=" or "&&" or "||"
            && Allowed(b.Left) && Allowed(b.Right),
        _ => false
    };
}
