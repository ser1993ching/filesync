using System.Reflection;

namespace FileSync.Tests;

/// <summary>
/// 骨架冒烟测试：确认解决方案内的全部模块均可加载，且不引用 SQLite。
/// </summary>
public class SkeletonTests
{
    [Fact]
    public void All_Modules_Load()
    {
        foreach (var module in new[]
                 {
                     "FileSync.Abstractions",
                     "FileSync.Core",
                     "FileSync.Storage",
                     "FileSync.Platform.Windows",
                     "FileSync.Engine",
                     "FileSync.Host",
                     "FileSync.Ui",
                 })
        {
            var assembly = Assembly.Load(module);
            Assert.Equal(module, assembly.GetName().Name);
        }
    }

    [Fact]
    public void No_Module_References_Sqlite()
    {
        foreach (var module in new[]
                 {
                     "FileSync.Abstractions",
                     "FileSync.Core",
                     "FileSync.Storage",
                     "FileSync.Platform.Windows",
                     "FileSync.Engine",
                     "FileSync.Host",
                     "FileSync.Ui",
                 })
        {
            var referenced = Assembly.Load(module).GetReferencedAssemblies().Select(a => a.Name!).ToArray();
            Assert.DoesNotContain(referenced, n => n.Contains("SQLite", StringComparison.OrdinalIgnoreCase));
        }
    }
}
