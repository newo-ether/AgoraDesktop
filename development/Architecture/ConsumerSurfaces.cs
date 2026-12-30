using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

// Inspect source declarations across the whole production tree. Framework and generated
// symbols may be absent here, so this supplements the build rather than replacing it.
internal sealed class ConsumerSurfaces
{
    private const string Desktop = "Agora.Execution.DesktopRuntime";
    private const string Store = "Agora.Storage.SqliteConversationStore";
    internal static readonly HashSet<string> Watched = new(StringComparer.Ordinal)
    {
        Desktop, Store, "AgoraDesktop.MainWindow", "AgoraDesktop.ChatComposer",
        "AgoraDesktop.PeerWindowSession", "Agora.Execution.FiloSession",
        "Agora.Execution.WebBrowserSession", "Agora.Execution.WebUiService",
        "Agora.Execution.ConversationRuntime"
    };

    private readonly Dictionary<SyntaxTree, SemanticModel> models;
    private readonly Action<string> count;

    internal ConsumerSurfaces(IEnumerable<SyntaxTree> files, Action<string> count)
    {
        this.count = count;
        var compilation = CSharpCompilation.Create("BoundaryCheck", files,
            [MetadataReference.CreateFromFile(typeof(object).Assembly.Location)]);
        models = compilation.SyntaxTrees.ToDictionary(t => t, t => compilation.GetSemanticModel(t));
    }

    internal static IEnumerable<string> Growth(IEnumerable<KeyValuePair<string, int>> measured,
        IReadOnlyDictionary<string, int> limits)
    {
        foreach (var (key, value) in measured)
        {
            int maximum = limits.GetValueOrDefault(key);
            if (value > maximum) yield return $"{key} increased from {maximum} to {value}";
        }
    }

    internal bool IsRuntime(ExpressionSyntax expression) =>
        expression.ToString() is "_runtime" or "this._runtime" ||
        Name(models[expression.SyntaxTree].GetTypeInfo(expression).Type) == Desktop;

    private static string? Name(ITypeSymbol? symbol) =>
        symbol?.OriginalDefinition.ToDisplayString(SymbolDisplayFormat.CSharpErrorMessageFormat).TrimEnd('?');

    internal void Inspect()
    {
        foreach (var (tree, model) in models)
        foreach (var node in tree.GetRoot().DescendantNodes())
        {
            if (node is ParameterSyntax { Type: { } receiver } parameter &&
                (parameter.Modifiers.Any(SyntaxKind.ThisKeyword) || parameter.Parent?.Parent is ExtensionBlockDeclarationSyntax))
            {
                var owner = Name(model.GetTypeInfo(receiver).Type);
                if (owner != null && Watched.Contains(owner))
                {
                    if (parameter.Parent?.Parent is ExtensionBlockDeclarationSyntax block)
                    {
                        foreach (var _ in block.Members) count("extension " + owner);
                    }
                    else count("extension " + owner);
                }
            }

            var type = node switch
            {
                ParameterSyntax p => p.Type,
                PropertyDeclarationSyntax p => p.Type,
                VariableDeclaratorSyntax { Parent: VariableDeclarationSyntax declaration } => declaration.Type,
                MethodDeclarationSyntax m => m.ReturnType,
                _ => null
            };
            if (type == null || node.FirstAncestorOrSelf<TypeDeclarationSyntax>() is not { } consumer) continue;
            // Count each declared edge once, independently of any alias or collection wrapper.
            // The type of a local 'var' can reveal an otherwise invisible aggregate dependency.
            var dependencies = AggregateTypes(model.GetTypeInfo(type).Type).Distinct();
            foreach (var dependency in dependencies)
            {
                var name = FullName(consumer);
                if (name == dependency) continue;
                string metric = dependency == Desktop ? "runtime-consumer " : "store-consumer ";
                count(metric + name);
                bool retained = node is PropertyDeclarationSyntax ||
                    node is VariableDeclaratorSyntax { Parent.Parent: FieldDeclarationSyntax } ||
                    node is ParameterSyntax { Parent.Parent: TypeDeclarationSyntax };
                if (retained)
                {
                    var kind = dependency == Desktop ? "runtime-retained " : "store-retained ";
                    count(kind + name);
                }
                if (dependency == Desktop && name == "AgoraDesktop.MainWindow")
                    count("window-runtime-site " + tree.FilePath);
            }
        }
    }

    private static IEnumerable<string> AggregateTypes(ITypeSymbol? symbol)
    {
        if (symbol?.Name is "DesktopRuntime" or "SqliteConversationStore" && Name(symbol) is Desktop or Store)
            yield return Name(symbol)!;
        if (symbol is IArrayTypeSymbol array)
            foreach (var nested in AggregateTypes(array.ElementType)) yield return nested;
        if (symbol is INamedTypeSymbol generic)
            foreach (var argument in generic.TypeArguments)
                foreach (var nested in AggregateTypes(argument)) yield return nested;
    }

    internal static string FullName(TypeDeclarationSyntax type)
    {
        var names = type.AncestorsAndSelf().Reverse().Select(node => node switch
        {
            BaseNamespaceDeclarationSyntax ns => ns.Name.ToString(),
            TypeDeclarationSyntax t => t.Identifier.ValueText + (t.Arity == 0 ? "" : "`" + t.Arity),
            _ => null
        });
        return string.Join(".", names.Where(n => n != null));
    }
}
