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
var inventory = new SortedDictionary<string, int>(StringComparer.Ordinal);
const int maxLines = 200;
const int maxParameters = 12;
var routineCount = 0;
var declarations = new List<TypeDeclarationSyntax>();
foreach (var project in dependencies.Keys.Concat(["Agora.Runtime.Tests", "AgoraDesktop.UiTests"]))
{
    var production = dependencies.TryGetValue(project, out var allowed);
    var file = Path.Combine(project, project + ".csproj");
    foreach (var reference in XDocument.Load(file).Descendants("ProjectReference"))
    {
        var name = Path.GetFileNameWithoutExtension(reference.Attribute("Include")!.Value.Replace('\\', '/'));
        if (production && !allowed!.Contains(name, StringComparer.Ordinal)) issues.Add($"{project} references {name}");
    }
    foreach (var path in Directory.EnumerateFiles(project, "*.cs", SearchOption.AllDirectories))
    {
        var relative = path.Replace('\\', '/');
        if (relative.Split('/').Any(p => p is "bin" or "obj" or "generated" or "vendor" or "thirdparty")) continue;
        var tree = CSharpSyntaxTree.ParseText(File.ReadAllText(path), path: relative);
        issues.AddRange(tree.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).Select(d => d.ToString()));
        var syntax = tree.GetRoot();
        // Conditional compilation must not hide an extra partial declaration.
        foreach (var inactive in syntax.DescendantTrivia().Where(t => t.IsKind(SyntaxKind.DisabledTextTrivia)))
        {
            if (SyntaxFactory.ParseTokens(inactive.ToString()).Any(t => t.ValueText == "partial"))
                issues.Add($"Move conditional partial declarations into an unconditional source file: {relative}");
        }
        InspectDeclarations(syntax, relative, production);
        if (production) declarations.AddRange(syntax.DescendantNodes().OfType<TypeDeclarationSyntax>());
    }
}
if (declarations.Count == 0) throw new InvalidOperationException("No source files found.");

void InspectDeclarations(SyntaxNode rootNode, string file, bool production)
{
    var ordinals = new Dictionary<string, int>(StringComparer.Ordinal);
    foreach (var node in rootNode.DescendantNodes())
    {
        if (node is TypeDeclarationSyntax type && type.Modifiers.Any(SyntaxKind.PartialKeyword))
        {
            var part = $"partial {FullName(type)} {file}";
            inventory[part] = inventory.GetValueOrDefault(part) + 1;
        }
        if (!production) continue;
        var (name, parameters) = node switch
        {
            MethodDeclarationSyntax m => (m.Identifier.ValueText, m.ParameterList.Parameters.Count),
            ConstructorDeclarationSyntax c => (".ctor", c.ParameterList.Parameters.Count),
            TypeDeclarationSyntax { ParameterList: { } list } => (".primary", list.Parameters.Count),
            LocalFunctionStatementSyntax f => (f.Identifier.ValueText, f.ParameterList.Parameters.Count),
            DelegateDeclarationSyntax d => (d.Identifier.ValueText, d.ParameterList.Parameters.Count),
            _ => ("", -1)
        };
        if (parameters < 0) continue;
        routineCount++;
        var owner = node.AncestorsAndSelf().OfType<TypeDeclarationSyntax>().FirstOrDefault();
        var id = $"{file} {(owner == null ? "" : FullName(owner))}.{name}";
        int ordinal = ordinals[id] = ordinals.GetValueOrDefault(id) + 1;
        var span = node.GetLocation().GetLineSpan();
        var lines = span.EndLinePosition.Line - span.StartLinePosition.Line + 1;
        if (node is not TypeDeclarationSyntax && lines > maxLines) inventory[$"length {id}#{ordinal}"] = lines;
        if (parameters > maxParameters) inventory[$"parameters {id}#{ordinal}"] = parameters;
    }
}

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

var inventoryPath = Path.Combine(root, "development", "Architecture", "declarations.tsv");
Console.WriteLine($"Checked {routineCount} routines and {inventory.Keys.Count(k => k.StartsWith("partial "))} partial declaration sites.");
if (args is ["--propose-declarations", var proposal])
{
    if (File.Exists(proposal)) throw new InvalidOperationException("Choose a new proposal path.");
    File.WriteAllLines(proposal, inventory.Select(pair => $"{pair.Value}\t{pair.Key}"));
    return issues.Count == 0 ? 0 : 1;
}
var reviewed = File.ReadLines(inventoryPath).Select(line => line.Split('\t'))
    .ToDictionary(row => row[1], row => int.Parse(row[0]), StringComparer.Ordinal);
foreach (var (key, actual) in inventory)
{
    if (actual <= reviewed.GetValueOrDefault(key)) continue;
    var advice = key.StartsWith("partial ", StringComparison.Ordinal)
        ? "Keep one hand-written owner. A generator exception needs explicit review."
        : "Split the responsibility or narrow the interface.";
    issues.Add($"{key} = {actual}. {advice}");
}
foreach (var (key, limit) in reviewed)
{
    if (inventory.GetValueOrDefault(key) >= limit) continue;
    if (key.StartsWith("partial ", StringComparison.Ordinal)) issues.Add($"Remove retired allowance: {key}");
    else Console.WriteLine($"Can tighten {key} to {inventory.GetValueOrDefault(key)}");
}

if (args is ["--propose", var output])
{
    if (File.Exists(output)) throw new InvalidOperationException("Review a separate proposal first.");
    File.WriteAllLines(output, counts.Select(pair => $"{pair.Value}\t{pair.Key}"));
}
else if (args.Length != 0) throw new ArgumentException("Expected no arguments, --propose <file> or --propose-declarations <file>.");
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
