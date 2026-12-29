using System.Xml.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

var root = Directory.GetCurrentDirectory();
if (!File.Exists(Path.Combine(root, "AgoraDesktop.slnx")))
    throw new InvalidOperationException("Run this check from the AgoraDesktop repository root.");
var baseline = Path.Combine(root, "development", "Architecture", "limits.tsv");
var counts = new SortedDictionary<string, int>(StringComparer.Ordinal);
var dependencies = new Dictionary<string, string[]>(StringComparer.Ordinal)
{
    ["AgoraDesktop"] = ["Agora.Execution"],
    ["Agora.Execution"] = ["Agora.Providers", "Agora.Runtime", "Agora.Storage"],
    ["Agora.Storage"] = ["Agora.Runtime"],
    ["Agora.Providers"] = [],
    ["Agora.Runtime"] = []
};
var issues = new List<string>();
var declarations = new List<TypeDeclarationSyntax>();
foreach (var (project, allowed) in dependencies)
{
    var file = Path.Combine(project, project + ".csproj");
    foreach (var reference in XDocument.Load(file).Descendants("ProjectReference"))
    {
        var name = Path.GetFileNameWithoutExtension(reference.Attribute("Include")!.Value.Replace('\\', '/'));
        if (!allowed.Contains(name, StringComparer.Ordinal)) issues.Add($"{project} references {name}");
    }
    foreach (var path in Directory.EnumerateFiles(project, "*.cs", SearchOption.AllDirectories))
    {
        var relative = path.Replace('\\', '/');
        if (relative.Split('/').Any(p => p is "bin" or "obj" or "generated" or "vendor" or "thirdparty")) continue;
        var tree = CSharpSyntaxTree.ParseText(File.ReadAllText(path), path: relative);
        issues.AddRange(tree.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).Select(d => d.ToString()));
        declarations.AddRange(tree.GetRoot().DescendantNodes().OfType<TypeDeclarationSyntax>());
    }
}
if (declarations.Count == 0) throw new InvalidOperationException("No source files found.");

void Count(string key) => counts[key] = counts.GetValueOrDefault(key) + 1;

foreach (var group in declarations.GroupBy(FullName).OrderBy(g => g.Key, StringComparer.Ordinal))
{
    var parts = group.ToArray();
    var members = parts.SelectMany(t => t.Members).ToArray();
    var fields = members.OfType<FieldDeclarationSyntax>().Where(f => !f.Modifiers.Any(SyntaxKind.ConstKeyword))
        .SelectMany(f => f.Declaration.Variables).ToArray();
    var lines = parts.Sum(t =>
    {
        var span = t.GetLocation().GetLineSpan();
        return span.EndLinePosition.Line - span.StartLinePosition.Line + 1;
    });
    if (lines > 800)
    {
        counts[$"lines {group.Key}"] = lines;
        counts[$"fields {group.Key}"] = fields.Length;
        counts[$"public {group.Key}"] = members.Count(m => m.Modifiers.Any(SyntaxKind.PublicKeyword));
        counts[$"methods {group.Key}"] = members.OfType<MethodDeclarationSyntax>().Count();
        Console.WriteLine($"{group.Key}  {parts.Length} parts  {lines} lines  {fields.Length} fields");
    }

    var owners = fields.ToLookup(f => f.Identifier.ValueText, f => f.SyntaxTree.FilePath);
    foreach (var part in parts)
    {
        var path = part.SyntaxTree.FilePath;
        var key = $"{group.Key} {Path.GetFileName(path)}";
        foreach (var node in part.DescendantNodes(n => n == part || n is not TypeDeclarationSyntax))
        {
            switch (node)
            {
                case CatchClauseSyntax { Filter: null, Block.Statements.Count: 0 } clause
                    when clause.Declaration?.Type.ToString() is null or "Exception" or "System.Exception":
                    Count("empty-catch " + key);
                    break;
                case MemberAccessExpressionSyntax access when group.Key == "AgoraDesktop.MainWindow" &&
                    access.Expression.ToString() == "_runtime" && access.Name.Identifier.ValueText is "Store" or "Host":
                    Count("window-" + access.Name.Identifier.ValueText + " " + key);
                    break;
                case InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax call }
                    when call.Name.Identifier.ValueText is "Wait" or "WaitAll" or "WaitAny" or "GetResult":
                    Count("blocking-call " + key);
                    break;
                case AssignmentExpressionSyntax { Left: MemberAccessExpressionSyntax subscribed } handler
                    when handler.IsKind(SyntaxKind.AddAssignmentExpression) &&
                         subscribed.Expression.ToString().StartsWith("_runtime", StringComparison.Ordinal):
                    Count("runtime-subscription " + key);
                    break;
                case AssignmentExpressionSyntax assignment when parts.Length > 1:
                    var target = assignment.Left switch
                    {
                        IdentifierNameSyntax id => id.Identifier.ValueText,
                        MemberAccessExpressionSyntax { Expression: ThisExpressionSyntax } member => member.Name.Identifier.ValueText,
                        _ => null
                    };
                    if (target != null && owners.Contains(target) && !owners[target].Contains(path))
                        Count("other-part-write " + key);
                    break;
            }
        }
    }
}

if (args is ["--propose", var output])
{
    if (Path.GetFullPath(output) == baseline) throw new InvalidOperationException("Review a separate proposal first.");
    File.WriteAllLines(output, counts.Select(pair => $"{pair.Value}\t{pair.Key}"));
}
else if (args.Length != 0) throw new ArgumentException("Expected no arguments or --propose <file>.");
else
{
    var limits = File.ReadLines(baseline).Select(line => line.Split('\t'))
        .ToDictionary(row => row[1], row => int.Parse(row[0]), StringComparer.Ordinal);
    foreach (var (key, value) in counts)
    {
        var max = limits.GetValueOrDefault(key);
        if (value > max) issues.Add($"{key} increased from {max} to {value}");
    }
    foreach (var (key, limit) in limits)
        if (counts.GetValueOrDefault(key) < limit) Console.WriteLine($"Can tighten {key} to {counts.GetValueOrDefault(key)}");
}
foreach (var issue in issues) Console.Error.WriteLine(issue);
return issues.Count == 0 ? 0 : 1;

static string FullName(TypeDeclarationSyntax type)
{
    var names = type.AncestorsAndSelf().Reverse().Select(node => node switch
    {
        BaseNamespaceDeclarationSyntax ns => ns.Name.ToString(),
        TypeDeclarationSyntax t => t.Identifier.ValueText + (t.Arity == 0 ? "" : "`" + t.Arity),
        _ => null
    });
    return string.Join(".", names.Where(n => n != null));
}
