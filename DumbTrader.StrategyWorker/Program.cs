using System.Reflection;
using System.Runtime.Loader;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace DumbTrader.StrategyWorker;

internal static class Program
{
    private static readonly CSharpParseOptions ParseOptions = new(LanguageVersion.CSharp13);

    private static int Main(string[] args)
    {
        if (args is ["--probe-child"]) return 9;
        if (args.Length != 0) return 2;
        Console.InputEncoding = WorkerProtocol.Utf8;
        Console.OutputEncoding = WorkerProtocol.Utf8;
        Func<WorkerInput, ScriptResult>? strategy = null;
        try
        {
            var authorized = false;
            while (WorkerProtocol.Read<WorkerRequest>(Console.In) is { } request)
            {
                WorkerReply reply;
                switch (request.Operation)
                {
                    case "probe" when !authorized:
                        reply = IsolationProbe.Check(request);
                        authorized = reply.Ok;
                        break;
                    case "compile" when authorized && strategy is null:
                        (strategy, reply) = Compile(request.Source);
                        break;
                    case "step" when strategy is not null && request.Input is { } input:
                        reply = Evaluate(strategy, input);
                        break;
                    default:
                        reply = new(false, ["지원하지 않는 전략 워커 요청"]);
                        break;
                }
                WorkerProtocol.Write(Console.Out, reply);
            }
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Strategy worker failed ({ex.GetType().Name}).");
            return 1;
        }
    }

    private static (Func<WorkerInput, ScriptResult>?, WorkerReply) Compile(string? code)
    {
        if (string.IsNullOrWhiteSpace(code) || code.Length > WorkerProtocol.MaximumSource)
            return (null, new(false, ["전략 소스의 길이를 확인하세요."]));
        var block = SyntaxFactory.ParseStatement("{\n" + code + "\n}", options: ParseOptions, consumeFullText: true);
        if (block is not BlockSyntax || block.ContainsDirectives || block.ContainsSkippedText)
            return (null, new(false, ["전략 본문 한 개를 사용하세요. 전처리 지시문이나 외부 선언은 허용되지 않습니다."]));

        var source = """
            using System;
            using DumbTrader.StrategyWorker;
            namespace DumbTrader.Generated;
            internal static class Candidate
            {
                public static ScriptResult Decide(WorkerInput input)
                {
                    var Bar = input.Bar;
                    var History = input.History;
                    var Position = input.Position;
            #line 1 "strategy.cs"
            """ + "\n" + code + "\n" + """
            #line default
                }
            }
            """;
        var tree = CSharpSyntaxTree.ParseText(source, ParseOptions);
        var references = new[] { typeof(object).Assembly.Location, typeof(WorkerInput).Assembly.Location,
            Path.Combine(Path.GetDirectoryName(typeof(object).Assembly.Location)!, "System.Runtime.dll") };
        var compilation = CSharpCompilation.Create("DumbTraderResearchDraft", [tree],
            references.Select(path => MetadataReference.CreateFromFile(path)),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, optimizationLevel: OptimizationLevel.Release,
                deterministic: true, allowUnsafe: false));
        var compilerIssues = compilation.GetDiagnostics().Where(issue => issue.Severity == DiagnosticSeverity.Error)
            .Take(30).Select(issue => issue.ToString()).ToArray();
        if (compilerIssues.Length > 0) return (null, new(false, compilerIssues));
        var issues = Review(tree, compilation.GetSemanticModel(tree)).Take(30).ToArray();
        if (issues.Length > 0) return (null, new(false, issues));
        using var image = new MemoryStream();
        var emitted = compilation.Emit(image);
        if (!emitted.Success) return (null, new(false, emitted.Diagnostics.Take(30).Select(issue => issue.ToString()).ToArray()));
        image.Position = 0;
        var assembly = AssemblyLoadContext.Default.LoadFromStream(image);
        var method = assembly.GetType("DumbTrader.Generated.Candidate", throwOnError: true)!
            .GetMethod("Decide", BindingFlags.Public | BindingFlags.Static)!;
        return (method.CreateDelegate<Func<WorkerInput, ScriptResult>>(), new(true, []));
    }

    private static IEnumerable<string> Review(SyntaxTree tree, SemanticModel model)
    {
        foreach (var node in tree.GetRoot().DescendantNodes())
        {
            var location = node.GetLocation().GetMappedLineSpan();
            if (location.Path != "strategy.cs") continue;
            var allowed = node switch
            {
                ObjectCreationExpressionSyntax or ImplicitObjectCreationExpressionSyntax =>
                    model.GetSymbolInfo(node).Symbol?.ContainingType.ToDisplayString() is
                        "DumbTrader.StrategyWorker.ScriptResult" or "DumbTrader.StrategyWorker.WorkerTrace",
                InvocationExpressionSyntax =>
                    model.GetSymbolInfo(node).Symbol is IMethodSymbol method &&
                    method.ContainingType.ToDisplayString() == "System.Math",
                MemberAccessExpressionSyntax => AllowedMember(model.GetSymbolInfo(node).Symbol),
                ElementAccessExpressionSyntax element => model.GetTypeInfo(element.Expression).Type is IArrayTypeSymbol,
                AssignmentExpressionSyntax assignment => model.GetSymbolInfo(assignment.Left).Symbol is ILocalSymbol,
                PrefixUnaryExpressionSyntax unary when unary.IsKind(SyntaxKind.PreIncrementExpression)
                    || unary.IsKind(SyntaxKind.PreDecrementExpression) => model.GetSymbolInfo(unary.Operand).Symbol is ILocalSymbol,
                PostfixUnaryExpressionSyntax unary when unary.IsKind(SyntaxKind.PostIncrementExpression)
                    || unary.IsKind(SyntaxKind.PostDecrementExpression) => model.GetSymbolInfo(unary.Operand).Symbol is ILocalSymbol,
                TypeOfExpressionSyntax or RefExpressionSyntax or StackAllocArrayCreationExpressionSyntax
                    or ImplicitStackAllocArrayCreationExpressionSyntax or AwaitExpressionSyntax
                    or AnonymousFunctionExpressionSyntax or LocalFunctionStatementSyntax or UsingStatementSyntax
                    or LockStatementSyntax or UnsafeStatementSyntax or QueryExpressionSyntax
                    or InitializerExpressionSyntax => false,
                _ => true
            };
            if (!allowed)
                yield return $"{location.StartLinePosition.Line + 1}행 · 허용된 봉 DTO, 지역 변수, 수치 계산 및 ScriptResult만 사용할 수 있습니다.";
        }
    }

    private static bool AllowedMember(ISymbol? symbol) => symbol switch
    {
        IPropertySymbol property => !property.IsStatic && property.ContainingType.ToDisplayString() is
            "DumbTrader.StrategyWorker.WorkerBar" or "DumbTrader.StrategyWorker.WorkerInput" or "System.Array" or "System.DateTimeOffset",
        IMethodSymbol method => method.IsStatic && method.ContainingType.ToDisplayString() == "System.Math",
        IFieldSymbol field => field.IsConst && field.ContainingType.ToDisplayString() is
            "System.Math" or "DumbTrader.StrategyWorker.WorkerTraceKind",
        _ => false
    };

    private static WorkerReply Evaluate(Func<WorkerInput, ScriptResult> strategy, WorkerInput input)
    {
        if (input.History.Length > WorkerProtocol.MaximumHistory ||
            input.History.Any(bar => bar.ClosesAtUtc > input.Bar.OpensAtUtc))
            return new(false, ["완성봉 순서 또는 준비 데이터의 범위가 잘못되었습니다."]);
        try
        {
            var output = strategy(input);
            if (!WorkerProtocol.ValidTraces(output?.Traces))
                return new(false, ["차트 출력은 고유한 이름과 유한한 가격을 가진 8개 이하의 계열이어야 합니다. 구간 값은 0, 1 또는 null입니다."]);
            return output is { Success: true, Message: "BUY" or "SELL" or "HOLD", Count: >= 0 and <= 1000 }
                && (output.Message == "HOLD" ? output.Count == 0 : output.Count > 0)
                ? new(true, [], output) : new(false, ["전략의 방향·수량 반환 규약이 잘못되었습니다."]);
        }
        catch (Exception ex) { return new(false, [$"전략 실행 오류 ({ex.GetType().Name})"]); }
    }
}
