using FileSync.Abstractions.Paths;
using FileSync.Engine.Model;
using FileSync.Platform.Windows.Endpoints;

namespace FileSync.Tests;

/// <summary>
/// 排除规则「回显语义」的验收（T4.5 补充）。
///
/// ### 为什么要专门测这个
///
/// 规则的语法刻意保持最小（只有 <c>*</c> / <c>?</c> / <c>**</c> / 末尾 <c>/</c>），
/// 但有一处**极易误读且误读是静默的**：
///
/// <list type="bullet">
/// <item><c>node_modules</c> 语法合法，却**匹配不到** <c>node_modules/pkg.js</c>
///   （逐段精确匹配、段数必须相等）；</item>
/// <item><c>*.log</c> 语法合法，却**匹配不到** <c>sub/x.log</c>。</item>
/// </list>
///
/// 用户以为「整个目录都排掉了」、实际全量同步 —— 这是项目最不能接受的静默失效。
/// 既然语义不改（不加正则、不加取反），就必须**把「这条规则到底匹配什么」说清楚**。
/// 本组用例锁的就是那句说明不能退化成含糊的话。
/// </summary>
public sealed class ExcludeRuleScopeTests
{
    private static ExcludeRule Parse(string pattern)
    {
        Assert.True(ExcludeRuleSet.TryParse(pattern, out var rule, out var error), error);

        return rule;
    }

    [Fact]
    public void 不带斜杠的单段规则_必须警告不递归并给出正确写法()
    {
        var text = Parse("node_modules").DescribeScope();

        // 必须明确说「只匹配根下」+ 告诉用户正确写法，缺一不可：
        // 只说「不递归」用户不知道该写什么，只说写法没说清后果。
        Assert.Contains("只匹配根目录下", text, StringComparison.Ordinal);
        Assert.Contains("node_modules/", text, StringComparison.Ordinal);
        Assert.Contains("⚠", text, StringComparison.Ordinal);
    }

    /// <summary>
    /// ★ 单段通配规则（<c>*.log</c>）按「任意层级」匹配，与 <c>**/*.log</c> 等价。
    ///
    /// 旧语义是「只匹配根下」，用户以为写了「所有日志」实际只排掉了根层那两三个 ——
    /// 静默漏同步。现在改成自动跨层，并且回显要把这件事说清楚（不能带 ⚠）。
    /// </summary>
    [Fact]
    public void 单段通配规则_自动跨层不带警告()
    {
        var text = Parse("*.log").DescribeScope();

        Assert.Contains("任意层级", text, StringComparison.Ordinal);
        Assert.DoesNotContain("⚠", text, StringComparison.Ordinal);
    }

    [Fact]
    public void 带末尾斜杠的规则_是目录前缀_不带警告()
    {
        var text = Parse("dist/").DescribeScope();

        Assert.Contains("目录前缀", text, StringComparison.Ordinal);
        Assert.DoesNotContain("⚠", text, StringComparison.Ordinal);
    }

    [Fact]
    public void 双星规则_是跨层匹配_不带警告()
    {
        var text = Parse("**/*.tmp").DescribeScope();

        Assert.Contains("跨层", text, StringComparison.Ordinal);
        Assert.DoesNotContain("⚠", text, StringComparison.Ordinal);
    }

    [Fact]
    public void 多段精确规则_如实说明段数()
    {
        var text = Parse("a/b/c").DescribeScope();

        Assert.Contains("3 层", text, StringComparison.Ordinal);
        Assert.Contains("⚠", text, StringComparison.Ordinal);
    }

    /// <summary>
    /// ★ 行为与说明必须一致：<c>DescribeScope</c> 说的是真话。
    ///
    /// 这条是整组用例的锚 —— 说明文字是给人看的，匹配器才是真执行的。
    /// 如果哪天匹配语义改了而说明没改，这里会红。
    /// </summary>
    [Theory]
    [InlineData("node_modules", "node_modules/pkg.js", false)]
    [InlineData("node_modules/", "node_modules/pkg.js", true)]
    [InlineData("node_modules", "node_modules", true)]
    [InlineData("*.log", "x.log", true)]
    [InlineData("*.log", "sub/x.log", true)]
    [InlineData("*.log", "a/b/c/x.log", true)]
    [InlineData("**/*.log", "sub/x.log", true)]
    [InlineData("**/*.log", "a/b/c/x.log", true)]
    [InlineData("dist/", "dist/a/b.js", true)]
    public void 匹配行为与说明一致(string pattern, string path, bool expected)
    {
        var set = new ExcludeRuleSet([pattern]);
        var matches = set.Matches(RelativePath.Parse(path));

        Assert.Equal(expected, matches);

        // 说明里带 ⚠ 的那些，正好就是「用户可能以为能匹配、实际不能」的那几种写法。
        var describe = Parse(pattern).DescribeScope();
        if (!expected && pattern == "node_modules")
        {
            Assert.Contains("⚠", describe, StringComparison.Ordinal);
        }
    }

    /// <summary>
    /// ★ <c>*.log</c> 与 <c>**/*.log</c> 行为完全等价（含根下与任意深度）。
    ///
    /// 两种写法应该在所有深度上同生共死；只要有一处分歧，说明「自动跨层」没做实。
    /// </summary>
    [Theory]
    [InlineData("x.log")]
    [InlineData("sub/x.log")]
    [InlineData("a/b/c/x.log")]
    [InlineData("a/b/c/x.txt")]
    public void 单段通配与双星前缀完全等价(string path)
    {
        var shortForm = new ExcludeRuleSet(["*.log"]).Matches(RelativePath.Parse(path));
        var longForm = new ExcludeRuleSet(["**/*.log"]).Matches(RelativePath.Parse(path));

        Assert.Equal(longForm, shortForm);
    }
}
