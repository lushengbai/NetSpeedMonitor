# 网速监测小工具 (NetSpeedMonitor)

一个基于 **WPF (.NET 8)** 的桌面悬浮小组件，实时显示当前网络的上/下行速度。

![类型](https://img.shields.io/badge/.NET-8.0--windows-512BD4) ![UI](https://img.shields.io/badge/UI-WPF-blue)

## 功能

- **实时网速**：每秒刷新，↓ 下载 / ↑ 上传，自动换算 `B/s · KB/s · MB/s · GB/s`
- **比特/字节切换**：右键菜单可切换为比特显示，自动换算 `bps · Kbps · Mbps · Gbps`
- **实时曲线图**：窗口内绘制近 60 秒上/下行速度的滚动折线（上下行双色）
- **动态托盘图标**：托盘图标每秒实时绘制当前上/下行速率数字；双击图标显示/隐藏窗口
- **悬浮置顶**：无边框半透明圆角小窗，始终置顶，不占任务栏、不进 Alt+Tab
- **自由拖动**：按住窗体拖动到任意位置；右键可"锁定位置"防误拖
- **网卡选择**：右键菜单选择统计"全部（合计）"或某一块具体网卡
- **位置记忆**：窗口位置、所选网卡、锁定状态、显示单位保存在 `%AppData%\NetSpeedMonitor\settings.ini`
- **开机自启**：右键菜单一键写入/移除当前用户启动项

## 运行

需要已安装 [.NET 8 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/8.0)（开发机已具备 SDK）。

```bash
# 在项目目录下
dotnet run -c Release
```

## 编译 / 发布

```bash
# 编译
dotnet build -c Release

# 发布为依赖框架的单文件 exe（体积小，需目标机装有 .NET 8 桌面运行时）
dotnet publish -c Release -r win-x64 --self-contained false ^
  -p:PublishSingleFile=true -o publish

# 发布为自包含单文件 exe（无需目标机安装运行时，体积较大）
dotnet publish -c Release -r win-x64 --self-contained true ^
  -p:PublishSingleFile=true -o publish
```

生成的 `publish\NetSpeedMonitor.exe` 双击即可运行。

## 使用说明

| 操作 | 效果 |
| --- | --- |
| 左键拖动 | 移动小窗（未锁定时） |
| 右键 | 打开菜单：网络接口 / 以比特显示 / 锁定位置 / 开机自启动 / 退出 |
| 双击托盘图标 | 显示 / 隐藏悬浮窗 |

## 实现要点

- 通过 `System.Net.NetworkInformation.NetworkInterface.GetIPStatistics()` 读取每块网卡的累计收发字节数；
- `DispatcherTimer` 每秒采样一次，用两次采样的字节差 ÷ 时间差得到瞬时速率；
- 切换网卡后重置采样基线，避免出现瞬时尖峰；
- 曲线图保留最近 60 个采样点，按当前窗口内的最大值自适应纵向缩放；
- 托盘图标用 `System.Drawing` 每秒把上/下行速率绘制到 16×16 位图上，并显式 `DestroyIcon` 释放旧句柄；
- 窗口位置、所选网卡、锁定状态、比特/字节显示均持久化到 `settings.ini`。
