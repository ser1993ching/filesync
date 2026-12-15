# FileSync.Core（判定层 / Decision Core）

**定位**：纯计算。给定「基线 + A 侧 + B 侧」三方状态，算出这一条路径**该怎么办**。不碰磁盘、不碰网络、不碰 UI（User Interface，用户界面）。

## 功能

| 类型 | 作用 |
|---|---|
| `ThreeWayMerge` | 三方判定表：对比基线（Base）、本地（A）、远端（B）三份状态，输出一个动作（复制 A→B、复制 B→A、保留双方、删除、无法判定…）与判定依据 |
| `ContentFingerprint` | 三级指纹：`Metadata`（大小/时间/文件 ID，只能初筛）、`Quick`（头尾采样，只能减少算全哈希的概率）、`Full`（完整 SHA-256，**只有它能证明内容相同**） |
| `PathState` / `SideObservation` / `BaseEntry` | 判定输入的数据形状；`SideObservation` 带可信度，扫描不完整时判定必须降级而不是猜 |
| `SyncDecision` | 判定结果的枚举（动作集合） |

## 技术原理（通俗版）

同步的难点不是「复制文件」，而是**判断「谁改了什么」**。只有 A/B 两份状态时无法区分「B 删了文件」和「A 新建了文件」——所以需要第三份：上次同步完成时的基线。

规则极简：

1. 一侧与基线相同 → 看另一侧，另一侧变了就同步过去。
2. 两侧都变了且内容不同 → 冲突，默认 `KeepBoth`（两份都留，不覆盖）。
3. **「变没变」只看完整指纹**，不看时间戳。时间戳在 NAS（Network Attached Storage，网络附加存储）上会被截断、复制或快照改写，信它等于制造假同步。
4. 指纹算不出来 → 结果 `Unknown`，**停下来等人**，不猜。

## 依赖方向

```
FileSync.Core → FileSync.Abstractions
```

本层没有 IO 调用，因此全部可单测；判定表的每一行都有对应用例（`ThreeWayMergeTableTests`），
另有随机模型测试（`ThreeWayMergeModelTests`）用随机操作序列反查「判定 + 执行后两端是否收敛」。

## 术语

| 缩写 | 全称 | 中文 |
|---|---|---|
| SHA | Secure Hash Algorithm | 安全散列算法（此处为 SHA-256） |
| A/B | — | 同步的两端，地位对等 |
| Base | — | 基线：上次同步完成时的共同状态 |
