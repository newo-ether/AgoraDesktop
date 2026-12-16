using Microsoft.Data.Sqlite;
using Xunit;

[assembly: AssemblyFixture(typeof(Agora.Runtime.Tests.TestStorage))]

namespace Agora.Runtime.Tests;

// Keep nested archive and media paths short even when the checkout is deeply nested.
public sealed class TestStorage : IDisposable
{
    private static readonly DirectoryInfo Directory = System.IO.Directory.CreateTempSubdirectory("agora-");
    internal static string Root => Directory.FullName;

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        Directory.Delete(recursive: true);
    }
}
