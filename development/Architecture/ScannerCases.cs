internal static class ScannerCases
{
    internal static readonly Dictionary<string, string> Files = new()
    {
        ["aliases.cs"] = "global using Database = Agora.Storage.SqliteConversationStore;",
        ["service.cs"] = """
            namespace Agora.Storage { public class SqliteConversationStore {} }
            namespace Agora.Execution
            {
                public sealed class DesktopRuntime
                {
                    public Agora.Storage.SqliteConversationStore Store { get; }
                    private int first, second;
                    public void Run() {}
                }
            }
            namespace Other { public class DesktopRuntime { public int Store; } }
            """,
        ["window.cs"] = """
            using Engine = Agora.Execution.DesktopRuntime;
            namespace AgoraDesktop;
            partial class MainWindow(Engine engine)
            {
                private Engine _runtime = engine;
                private int count;
                public void Select()
                {
                    var alias = this._runtime;
                    var storage = alias?.Store;
                    var unrelated = new Other.DesktopRuntime().Store;
                }
            }
            static class Helpers
            {
                public static void Hidden(this Engine target) {}
                extension(Engine origin) { public int Extra => 1; }
                public static void Harmless(this Other.DesktopRuntime other) {}
            }
            """,
        ["actions.cs"] = """
            namespace AgoraDesktop;
            partial class MainWindow
            {
                public void Reset() { this._runtime = null; count++; }
            }
            sealed class Bag(System.Func<Agora.Execution.DesktopRuntime> get) { private Database first, second; }
            """ + "\nclass NewOversized {\n" + new string('\n', 800) + "}"
    };

    internal static void Verify(IDictionary<string, int> observed, IDictionary<string, int> declarations, List<string> errors)
    {
        if (errors.Count > 0) throw new InvalidOperationException(string.Join("\n", errors));
        void Expect(string metric, int value)
        {
            if (!observed.TryGetValue(metric, out var actual) || actual != value)
                throw new InvalidOperationException($"Expected {metric} = {value}, got {actual}");
        }
        Expect("methods Agora.Execution.DesktopRuntime", 1);
        Expect("fields Agora.Execution.DesktopRuntime", 2);
        Expect("public Agora.Execution.DesktopRuntime", 2);
        Expect("auto-property Agora.Execution.DesktopRuntime", 1);
        Expect("methods Agora.Storage.SqliteConversationStore", 0);
        Expect("methods AgoraDesktop.MainWindow", 2);
        Expect("primary AgoraDesktop.MainWindow", 1);
        Expect("extension Agora.Execution.DesktopRuntime", 2);
        Expect("window-Store AgoraDesktop.MainWindow window.cs", 1);
        Expect("other-part-write AgoraDesktop.MainWindow actions.cs", 2);
        Expect("runtime-consumer AgoraDesktop.Bag", 1);
        Expect("runtime-retained AgoraDesktop.Bag", 1);
        Expect("store-retained AgoraDesktop.Bag", 2);
        Expect("runtime-retained AgoraDesktop.MainWindow", 2);
        Expect("window-runtime-site window.cs", 3);
        if (declarations.Count != 2 || !observed.ContainsKey("lines AgoraDesktop.NewOversized") ||
            observed.ContainsKey("methods Other.DesktopRuntime"))
            throw new InvalidOperationException("Lost a partial site, the discovery threshold or namespace isolation.");
        var limits = observed.ToDictionary(pair => pair.Key, pair => pair.Value);
        if (ConsumerSurfaces.Growth(observed, limits).Any())
            throw new InvalidOperationException("An unchanged budget failed.");
        limits["public Agora.Execution.DesktopRuntime"]--;
        limits.Remove("extension Agora.Execution.DesktopRuntime");
        limits.Remove("runtime-consumer AgoraDesktop.Bag");
        if (ConsumerSurfaces.Growth(observed, limits).Count() != 3)
            throw new InvalidOperationException("A new aggregate, receiver or public member escaped.");
        Console.WriteLine("Passed focused surface, partial, alias, aggregate, extension and discovery cases.");
    }
}
