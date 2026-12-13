namespace FileSync.Experiments;

/// <summary>
/// 合成数据集生成器（宽目录 + 深层目录 + 4KB 小文件 + 大文件）。
///
/// 形状来自 docs/v3-低内存存储与扫描架构.md §6「建议测试集」：
/// 1 万 / 10 万 / 100 万文件、宽目录与深层目录、大量 4KB 小文件与若干 1GB 大文件。
///
/// 单独抽出来是为了让 `scan-memory`（阶段 0 原型）与 `memory-acceptance`（阶段 1 产品实现）
/// 用**同一棵树**，两边的曲线才能对比。
/// </summary>
public static class SyntheticTree
{
    /// <summary>生成一棵树，返回实际创建的文件数。</summary>
    public static long Create(
        string root,
        long fileCount,
        int dirs,
        int deepDepth,
        int largeFiles,
        int largeSizeMb,
        TextWriter output)
    {
        Directory.CreateDirectory(root);

        var small = new byte[4096];
        Array.Fill(small, (byte)'x');

        var created = 0L;
        var perDir = Math.Max(1, fileCount / Math.Max(1, dirs));

        for (var d = 0; d < dirs; d++)
        {
            var dir = Path.Combine(root, $"d{d:D4}");
            Directory.CreateDirectory(dir);

            for (var f = 0; f < perDir && created < fileCount; f++)
            {
                File.WriteAllBytes(Path.Combine(dir, $"f{f:D6}.bin"), small);
                created++;
            }
        }

        // 深层目录：验证递归枚举不会把整棵树压进内存。
        var deep = root;
        for (var level = 0; level < deepDepth; level++)
        {
            deep = Path.Combine(deep, $"level{level:D3}");
            Directory.CreateDirectory(deep);
            File.WriteAllBytes(Path.Combine(deep, "leaf.bin"), small);
            created++;
        }

        // 若干大文件：验证哈希过程不会整文件进内存。
        for (var i = 0; i < largeFiles; i++)
        {
            var path = Path.Combine(root, $"large{i}.bin");
            using var stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 1024 * 1024, FileOptions.SequentialScan);
            var block = new byte[1024 * 1024];
            Array.Fill(block, (byte)'z');
            for (var m = 0; m < largeSizeMb; m++)
            {
                stream.Write(block);
            }
        }

        output.WriteLine(
            $"已生成 {created} 个小文件（宽目录 {dirs} 个，深层目录 {deepDepth} 层，"
            + $"大文件 {largeFiles} 个 × {largeSizeMb} MB）到 {root}");

        return created;
    }
}
