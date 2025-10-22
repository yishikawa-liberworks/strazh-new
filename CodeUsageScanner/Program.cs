using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Build.Locator;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.FindSymbols;
using Microsoft.CodeAnalysis.MSBuild;
using Microsoft.CodeAnalysis.Text;

class Program
{
    // ← ここに“検出したい型（完全メタデータ名）”を列挙
    private static readonly string[] TargetMetadataNames =
    {
        // JwtBearer
        "Microsoft.AspNetCore.Authentication.JwtBearer.JwtBearerDefaults",
        "Microsoft.AspNetCore.Authentication.JwtBearer.JwtBearerOptions",

        // EF Core（代表型/拡張メソッド定義クラス）
        "Microsoft.EntityFrameworkCore.DbContext",
        "Microsoft.EntityFrameworkCore.DbSet`1",
        "Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions",
        "Microsoft.EntityFrameworkCore.RelationalDatabaseFacadeExtensions",
        "Microsoft.EntityFrameworkCore.Infrastructure.DatabaseFacade",

        // Pomelo MySQL
        "Pomelo.EntityFrameworkCore.MySql.Infrastructure.MySqlDbContextOptionsBuilder",
        "Pomelo.EntityFrameworkCore.MySql.Infrastructure.Internal.MySqlOptionsExtension",

        // Newtonsoft.Json
        "Newtonsoft.Json.JsonConvert",
        "Newtonsoft.Json.JsonSerializerSettings",

        // Serilog
        "Serilog.Log",
        "Serilog.LoggerConfiguration",
        "Serilog.Events.LogEventLevel",
        "Serilog.ILogger",
        "Serilog.Core.Logger",
        "Serilog.Sinks.File.LoggerConfigurationFileExtensions",
        "Serilog.Settings.Configuration.LoggerSettingsConfiguration",
        "Serilog.Extensions.Hosting.LoggerProviderCollection",

        // Swashbuckle
        "Swashbuckle.AspNetCore.SwaggerGen.SwaggerGenOptions",
        "Swashbuckle.AspNetCore.SwaggerUI.SwaggerUIOptions",

        // JWT
        "System.IdentityModel.Tokens.Jwt.JwtSecurityTokenHandler",

        // StyleCop（名前空間内の代表型）
        "StyleCop.Analyzers.StyleCopAnalyzers",
    };

    static async Task<int> Main(string[] args)
    {
        if (args.Length < 1)
        {
            Console.Error.WriteLine("Usage: CodeUsageScanner <path-to-sln-or-csproj>");
            return 1;
        }

        var path = Path.GetFullPath(args[0]);

        if (!File.Exists(path))
        {
            Console.Error.WriteLine($"Not found: {path}");
            return 2;
        }

        // 1) MSBuild を解決（最優先で呼ぶ）
        MSBuildLocator.RegisterDefaults();

        using var workspace = MSBuildWorkspace.Create();
        workspace.WorkspaceFailed += (_, e) => Console.Error.WriteLine($"[MSBuild] {e.Diagnostic}");

        Solution solution;
        if (path.EndsWith(".sln", StringComparison.OrdinalIgnoreCase))
        {
            Console.WriteLine("Loading solution...");
            solution = await workspace.OpenSolutionAsync(path);
        }
        else if (path.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))
        {
            Console.WriteLine("Loading project...");
            var project = await workspace.OpenProjectAsync(path);
            solution = project.Solution;
        }
        else
        {
            Console.Error.WriteLine("Please pass .sln or .csproj");
            return 3;
        }

        Console.WriteLine($"Loaded projects: {solution.Projects.Count()}");

        // 2) 型シンボル収集（参照アセンブリ含む）
        var targetTypes = await FindTargetTypesAsync(solution, TargetMetadataNames);
        if (targetTypes.Count == 0)
        {
            Console.Error.WriteLine("No target types found. Restore/build & TFM を確認してね。");
            return 4;
        }

        // 3) 出力準備
        var outName = "usages_by_class_method.csv";
        var outPath = Path.Combine(Environment.CurrentDirectory, outName);
        await using var sw = new StreamWriter(outPath);

        // ヘッダ
        var headers = new[]
        {
            "Target", "TargetKind", "Project",
            "Namespace", "Class", "ClassKind",
            "Member", "MemberKind", "Accessibility",
            "File", "StartLine", "StartCol", "EndLine", "EndCol",
            "Definition", "ReferenceText"
        };
        WriteRecord(sw, headers);

        // 4) 参照列挙（型本体 + 公開メンバー）
        foreach (var target in targetTypes)
        {
            // a) 型そのもの（継承、型注釈、nameof など）
            var typeRefs = await SymbolFinder.FindReferencesAsync(target, solution);
            await Dump(sw, target, "Type", typeRefs);

            // b) メンバー（拡張メソッドを含む公開系）
            foreach (var m in target.GetMembers().Where(IsPublicish))
            {
                var refs = await SymbolFinder.FindReferencesAsync(m, solution);
                await Dump(sw, m, m.Kind.ToString(), refs);
            }
        }

        Console.WriteLine($"Done. Output -> {outPath}");
        return 0;
    }

    // ----------------- helpers -----------------

    private static bool IsPublicish(ISymbol s) =>
        s.DeclaredAccessibility is Accessibility.Public
            or Accessibility.Internal
            or Accessibility.Protected
            or Accessibility.ProtectedOrInternal;

    private static async Task<List<INamedTypeSymbol>> FindTargetTypesAsync(
        Solution solution, IEnumerable<string> metadataNames)
    {
        var result = new List<INamedTypeSymbol>();
        foreach (var p in solution.Projects)
        {
            var comp = await p.GetCompilationAsync();
            if (comp is null) continue;

            foreach (var md in metadataNames)
            {
                var t = comp.GetTypeByMetadataName(md);
                if (t is null) continue;

                if (!result.Any(x => SymbolEqualityComparer.Default.Equals(x, t)))
                    result.Add(t);
            }
        }
        return result;
    }

    private static async Task Dump(
        StreamWriter sw,
        ISymbol targetSymbol,
        string targetKind,
        IEnumerable<ReferencedSymbol> refs)
    {
        foreach (var r in refs)
        {
            foreach (var loc in r.Locations)
            {
                var doc = loc.Document;
                var project = doc.Project.Name;
                var file = doc.FilePath ?? doc.Name;

                var text = await doc.GetTextAsync();
                var span = loc.Location.SourceSpan;

                // 行/列（開始・終了の両方）
                var start = text.Lines.GetLinePosition(span.Start);
                var end   = text.Lines.GetLinePosition(span.End);

                // 参照箇所の短いスニペット（1行分に限定）
                var lineText = text.Lines[start.Line].ToString();
                var snippet = lineText.Trim();

                // “この参照が存在するクラス/メソッドなど” を特定
                var (nsName, typeName, typeKind, memberName, memberKind, access) =
                    await GetContainerSymbolsAsync(doc, span);

                var record = new[]
                {
                    targetSymbol.ToDisplayString(),                 // Target
                    targetKind,                                      // TargetKind
                    project,                                         // Project
                    nsName,                                          // Namespace
                    typeName,                                        // Class
                    typeKind,                                        // ClassKind
                    memberName,                                      // Member
                    memberKind,                                      // MemberKind
                    access,                                          // Accessibility
                    file,                                            // File
                    (start.Line + 1).ToString(),                     // StartLine
                    (start.Character + 1).ToString(),                // StartCol
                    (end.Line + 1).ToString(),                       // EndLine
                    (end.Character + 1).ToString(),                  // EndCol
                    r.Definition.ToDisplayString(),                  // Definition
                    snippet                                          // ReferenceText
                };

                WriteRecord(sw, record);
            }
        }
    }

    private static async Task<(string nsName, string typeName, string typeKind,
                               string memberName, string memberKind, string access)>
        GetContainerSymbolsAsync(Document doc, TextSpan span)
    {
        var model = await doc.GetSemanticModelAsync().ConfigureAwait(false);
        var root = await doc.GetSyntaxRootAsync().ConfigureAwait(false);
        if (model is null || root is null)
            return ("", "", "", "", "", "");

        // いちばん手堅い：位置に最も近い“囲いシンボル”を取得
        var enclosing = model.GetEnclosingSymbol(span.Start);
        ISymbol? member = null;
        INamedTypeSymbol? type = null;

        if (enclosing != null)
        {
            // メンバー（メソッド/プロパティ/ローカル関数など）
            member = enclosing is INamespaceSymbol ? null : enclosing;
            // 外側の型（クラス/構造体/レコード…）
            type = enclosing.ContainingType;
        }

        // fallback：宣言ノードから逆上り（まれに必要）
        if (type is null)
        {
            var token = root.FindToken(span.Start);
            for (var n = token.Parent; n is not null; n = n.Parent)
            {
                var s = model.GetDeclaredSymbol(n);
                if (s is INamedTypeSymbol t) { type = t; break; }
            }
        }

        // 名前空間
        string nsName = "";
        if (type?.ContainingNamespace is { IsGlobalNamespace: false } ns)
            nsName = ns.ToDisplayString();

        string typeName   = type?.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat) ?? "";
        string typeKind   = type?.TypeKind.ToString() ?? "";

        string memberName = "";
        string memberKind = "";
        string access     = "";

        if (member != null)
        {
            memberName = member.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat);
            memberKind = member.Kind.ToString();
            access     = member.DeclaredAccessibility.ToString();
        }

        return (nsName, typeName, typeKind, memberName, memberKind, access);
    }

    // ---- CSV 安全出力（RFC4180） ----
    private static void WriteRecord(StreamWriter sw, IReadOnlyList<string> fields)
    {
        sw.WriteLine(string.Join(',', fields.Select(EscapeCsv)));
    }

    private static string EscapeCsv(string? s)
    {
        if (s is null) return "";
        bool mustQuote = s.Contains(',') || s.Contains('"') || s.Contains('\n') || s.Contains('\r');
        if (!mustQuote) return s;
        // " を "" に
        var doubled = s.Replace("\"", "\"\"");
        return $"\"{doubled}\"";
    }

}
