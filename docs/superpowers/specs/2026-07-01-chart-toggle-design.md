# 曲线图显示开关 —— 设计文档

- 日期：2026-07-01
- 状态：已确认，待实现
- 涉及文件：`MainWindow.xaml`、`MainWindow.xaml.cs`

## 背景与目标

主窗口底部有一个实时网速曲线图（`ChartCanvas` + 两条 `Polyline`）。每秒 `OnTick` 都会执行
`PushHistory()` 与 `UpdateChart()`，后者会重建两个 `PointCollection` 并触发 WPF 重绘 —— 这是
曲线图每秒的固定开销。

目标：给用户一个开关，可以关闭曲线图。关闭后不仅隐藏，还要**停止每秒的绘制计算**，
真正释放这部分资源（CPU / 分配）。这是本次的核心诉求（区别于「仅视觉隐藏、后台照常计算」）。

## 需求（关闭时的确定行为）

开关「关闭」时：

1. 曲线图从界面移除，窗口高度自动缩短。
2. 每秒的 `PushHistory()` 与 `UpdateChart()` 全部跳过 —— 关闭期间不采集历史、不绘制。

开关「打开」时：

3. 曲线图重新显示，窗口恢复高度。
4. 历史从当前时刻重新累积（清空旧数据），曲线随后数秒逐渐填满。

## 设计

### 1. 交互：右键菜单新增一项

沿用现有「以比特显示 / 锁定位置」等开关的完全相同模式，在 `MainWindow.xaml` 的
`Window.ContextMenu` 内新增一个可勾选菜单项，放在「以比特显示」下方：

```xml
<MenuItem x:Name="ChartItem" Header="显示曲线图" IsCheckable="True" Click="ChartItem_Click" />
```

- 勾选 = 显示曲线图。
- 默认勾选（默认显示，保持现有行为）。

### 2. 折叠曲线图：`Visibility` 配合现有的 `SizeToContent="Height"`

给包裹 Canvas 的那个 `Border`（`MainWindow.xaml` 第 58 行，`Height="30" Margin="0,7,0,0"`）
起名 `ChartBox`：

```xml
<Border x:Name="ChartBox" Height="30" Margin="0,7,0,0" CornerRadius="4" ... >
```

- 关闭时设 `ChartBox.Visibility = Visibility.Collapsed`。
- 窗口已是 `SizeToContent="Height"`，`Collapsed` 会连同该 Border 的上边距一起从布局中移除，
  窗口高度自动缩短（约 37px = 30 高 + 7 上边距）。
- 窗口按左上角（`Left` / `Top`）定位，高度缩短只从底部收缩，窗口位置不跳动，无需重新定位。

### 3. 停算：`OnTick` 内加一道门

在 `OnTick` 中，把曲线图相关调用用 `_showChart` 包起来：

```csharp
if (_showChart)
{
    PushHistory(down, up);
    UpdateChart();
}
```

关闭时二者都跳过，这是每秒实际省下的开销。文本显示（`DownText` / `UpText`）与托盘图标
更新不受影响，照常进行。

### 4. 重新打开：清空历史，从新数据开始

关闭期间跳过了 `PushHistory`，历史队列中残留的是关闭那一刻的旧数据。若不清空，重新打开会
先画出一段陈旧曲线，与「实时」语义不符。因此打开时清空历史队列与两条 `Polyline` 的点：

```csharp
private void ApplyChartVisibility()
{
    ChartBox.Visibility = _showChart ? Visibility.Visible : Visibility.Collapsed;
}

private void ChartItem_Click(object sender, RoutedEventArgs e)
{
    _showChart = ChartItem.IsChecked;
    if (_showChart)
    {
        _downHist.Clear();
        _upHist.Clear();
        DownLine.Points = new PointCollection();
        UpLine.Points = new PointCollection();
    }
    ApplyChartVisibility();
    SaveConfig();
}
```

**代价（可接受）**：重新打开后曲线需数秒重新填满，而非立即显示完整 60 秒 —— 这是
「省资源（关闭期间不采历史）」选项的自然结果，已与用户确认。

### 5. 初始应用

在 `OnLoaded` 里 `LoadConfig()` 之后，同步初始状态（与 `LockItem` / `BitsItem` 的初始化并列）：

```csharp
ChartItem.IsChecked = _showChart;
ApplyChartVisibility();
```

启动时无历史数据，无需清空。

### 6. 持久化：`settings.ini` 新增一行

- 新增字段 `private bool _showChart = true;`（默认显示）。
- `SaveConfig()` 增加一行 `Chart={(_showChart ? "1" : "0")}`。
- `LoadConfig()` 的 `switch` 增加 `case "Chart": _showChart = val == "1"; break;`。
- **向后兼容**：旧配置文件没有 `Chart` 键时，`_showChart` 保持默认值 `true`（显示），
  现有用户升级后行为不变。

## 改动范围

| 文件 | 改动 |
|---|---|
| `MainWindow.xaml` | ContextMenu 新增 `ChartItem`；给曲线图 Border 加 `x:Name="ChartBox"` |
| `MainWindow.xaml.cs` | 新增 `_showChart` 字段；`OnTick` 加门；新增 `ApplyChartVisibility()` 与 `ChartItem_Click`；`OnLoaded` 初始化；`LoadConfig` / `SaveConfig` 各加一处 |

不触碰工作区中已存在但未提交的「网卡列表缓存」相关改动，二者互不影响。

## 边界情况

- **曲线图折叠时的 `SizeChanged`**：折叠后 `ChartCanvas.ActualWidth/Height` 变为 0，
  `UpdateChart()` 有 `w <= 0 || h <= 0` 的早退保护，即便触发也不做无用功。重新显示时
  `SizeChanged` 会带真实尺寸触发一次重绘，符合预期。
- **配置损坏 / 缺失**：沿用现有 `try/catch` 与默认值策略，`_showChart` 缺省为 `true`。

## 非目标（YAGNI）

- 不在托盘菜单重复放置该开关（与其它开关保持一致，仅在窗口右键菜单）。
- 不提供曲线图样式/颜色/时长的额外配置。
- 不做动画式的折叠过渡。

## 验证方式

1. 启动应用，右键菜单出现「显示曲线图」且默认勾选，曲线图正常显示。
2. 取消勾选：曲线图消失，窗口高度缩短，位置不跳；观察每秒不再有曲线重绘。
3. 重新勾选：曲线图恢复，从空开始逐渐填满。
4. 关闭状态下退出并重启：曲线图仍为关闭（`settings.ini` 中 `Chart=0` 生效）。
5. 用旧的（无 `Chart` 键）`settings.ini` 启动：曲线图默认显示，行为不变。
