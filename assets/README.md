# assets —— 应用图标

| 文件 | 用途 |
|---|---|
| `filesync.svg` | **矢量源文件**（唯一真相，人工可编辑） |
| `filesync.ico` | Windows 图标资源（9 个尺寸），已接进 `FileSync.Ui.csproj` 的 `<ApplicationIcon>` |
| `filesync-16/20/24/32/40/48/64/128/256.png` | 各尺寸预览（文档、README、贴图用） |

## 设计意图（都是本项目的真实特点，不是通用「同步」图标）

1. **两个一模一样的文件夹** —— 产品把 A / B 两端当作「**地位对等**」的两端
   （README 首句）。所以两端**完全相同**（同样大小、同样形状、标签都在左上），
   刻意**不做镜像**：镜像会读成「主目录 → 副目录」，与「对等」相悖。
2. **中间两条反向箭头** —— 默认策略是 TwoWay 对等双向同步；
   KeepBoth（保留双方版本）意味着两个方向都要真正走一遍数据，不是单向复制。
3. **箭头画在文件夹之下** —— 箭杆从文件夹背后探出、箭头抵住对面文件夹，
   读起来就是「数据在两端之间来回搬运」。
4. **扁平纯几何、无渐变** —— 与 UI 的零框架 GDI 自绘风格一致。

## 配色（取自 UI 自身的常量，见 `src/FileSync.Ui/Win32Window.cs`）

| 用途 | 色值 | 出处 |
|---|---|---|
| 徽章底色 | `#23262E` | 深石墨：任务栏浅色/深色底上都稳 |
| 文件夹 | `#E9ECF1` | 近白：与 UI 的「面板灰 `#F7F7F7`」同族 |
| 同步箭头 | `#D77800` | **UI 强调色** `ColorAccent` |

## 重新生成

```bash
python tools/icon/make-icon.py assets
```

依赖 Pillow（**开发期工具，不参与 .NET 构建门禁**）。

### 一处必须知道的格式细节

`.ico` 里的条目**小尺寸用 BMP、>=128 用 PNG**，这是**故意**的：

- PNG 压缩体积小（整个 `.ico` 约 55 KB）；
- BMP 是**未压缩的像素**，测试侧可以纯托管解析
  （ICONDIR → ICONDIRENTRY → BITMAPINFOHEADER → BGRA），
  直接断言「图标里真的有那个品牌橙」—— 不用引 PNG 解码库，也不用跨进程读 GDI。

所以**别把 32×32 也改成 PNG**，否则 `UiWindowStartupTests` 里
「图标资源里有本项目的强调橙」那条用例会红。

## 相关门禁

- `UiWindowStartupTests.可执行文件里有应用图标组`
  —— 钉住「.NET SDK 把 `<ApplicationIcon>` 的图标组放在 **RT_GROUP_ICON id=32512**」
  这个**外部假设**（SDK 一旦改 id，窗口图标会静默变回系统默认图标，界面看起来只是图标不对、不会报错）；
- `UiWindowStartupTests.图标资源里有本项目的强调橙而不是系统默认图标`
  —— 纯托管解 64×64 那帧的 BGRA 像素，断言里面有品牌橙；
- `UiWindowStartupTests.图标源文件用的是UI强调色`
  —— 查 SVG 源文件里的字面色值（渲染后的 `.ico` 里精确的 `#D77800` 会被抗锯齿稀释，这条查的是「设计上就是这个色」）；
- `UiWindowStartupTests.图标资源包含全部需要的尺寸`
  —— 9 个尺寸齐全，缺了 Windows 会临时缩放、看起来发虚。

## 与窗口图标的接线

窗口图标取自**本模块的资源**：

```csharp
var icon = LoadIcon(instance, (IntPtr)32512);   // RT_GROUP_ICON id=32512
```

而不是系统的 IDI_APPLICATION —— 否则标题栏 / 任务栏会挂一个系统默认图标。
详见 `WORKLOG` §78。
