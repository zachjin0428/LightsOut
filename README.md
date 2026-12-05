# LightsOut 关灯

一个面向 Windows 11 的多屏“关灯”小工具：所有显示器全屏输出纯黑、黑层置顶、鼠标隐藏，按 `ESC` 退出并恢复原来的电源方案。

## 一键使用

1. 双击 **`关灯.bat`**，或者直接双击 **`LightsOut.exe`**。
2. Windows 会弹出 UAC 管理员权限提示（修改电源方案需要管理员权限），选择“是”。
3. 所有屏幕变黑。程序会创建一个临时节能电源方案并启用。
4. 按 **`ESC`** 退出。程序会：

   - 恢复启动前的电源方案；
   - 删除临时电源方案；
   - 执行可选的风扇恢复脚本；
   - 恢复鼠标指针。

> `ESC` 使用全局低级键盘钩子，黑层没有焦点时也能退出。若极少数环境拦截了全局钩子，黑层本身也会响应 `ESC`。

## 它具体做了什么

| 项目 | 行为 |
|---|---|
| 黑屏 | 按当前所有显示器分别创建一个无边框、置顶、纯黑窗口，覆盖任务栏 |
| 鼠标 | 黑层上使用透明光标，并拦截 `WM_SETCURSOR` |
| 黑层置顶 | 每秒重新置顶一次，防止被普通窗口盖住 |
| 电源模式 | 复制“节能”方案为临时方案，设为活动方案 |
| CPU | 临时方案中最大处理器性能默认限制为 25%，并禁用睿频/性能加速 |
| 散热策略 | 临时方案中设为“被动”：先降频，再让 BIOS 提高风扇 |
| 防休眠 | 黑屏期间请求保持显示器和系统唤醒（可在配置里关闭） |
| 退出恢复 | 切换回原方案并删除临时方案；状态文件用于崩溃后的补救 |
| 风扇 | 通过降热间接降低 BIOS 风扇曲线；可选厂商工具钩子做直接控制 |

程序不会把临时方案写入你的原方案，退出时原方案保持原样。

## 关于风扇，请先读这一段

Windows 没有通用的“设置风扇转速”API。台式机风扇由主板 BIOS/EC 或厂商软件控制，笔记本由厂商 EC/服务控制。**任何声称能通用调节所有风扇 RPM 的工具，通常都在直接写硬件寄存器，误写可能导致风扇停转或过热。**

所以本程序采用安全的做法：

1. 把 CPU 最大性能限制到 25%（可配置），禁用睿频；
2. 将系统散热策略设为“被动”；
3. 发热下降后，主板/BIOS 的风扇曲线会自然把转速降下来；
4. 如果你的厂商工具提供命令行，可把“安静/恢复”命令放进风扇钩子，实现直接切换。

### 你这台机器的特别说明

当前机器是 **i9-14900KF + 技嘉 Z790 AORUS ELITE X WIFI7**，并安装了 GIGABYTE Control Center：

- 机箱/CPU 风扇曲线主要由 **BIOS Smart Fan 6** 或 **GIGABYTE Control Center** 管理；
- 技嘉 Control Center 没有公开且稳定的命令行风扇接口，因此本程序**不会**去调用未公开的 EC/WMI 方法直接改风扇，避免风险；
- 程序降低 CPU 功耗与发热后，风扇会按现有曲线自动降速。若曲线本身很激进，降速可能不明显；
- 想要一键切换明确的“安静曲线”，可以在 BIOS 里保存一个安静曲线，或在有 CLI 的厂商/第三方风扇工具上写 `fan-quiet.cmd` / `fan-restore.cmd`。

风扇转速通常不会瞬间变化：温度下降需要几秒到几十秒。

## 文件说明

| 文件 | 用途 |
|---|---|
| `LightsOut.exe` | 主程序，双击即可（自动申请管理员权限） |
| `关灯.bat` | 一键启动的批处理入口 |
| `恢复.bat` | 崩溃/强杀后的手动恢复入口 |
| `lightsout.ini` | 可选配置 |
| `LightsOut.cs` | 完整源代码 |
| `build.ps1` | 重新编译脚本 |
| `fan-quiet.cmd.example` | 可选的“进入安静模式”钩子模板 |
| `fan-restore.cmd.example` | 可选的“恢复风扇”钩子模板 |

运行时状态和日志在：

```
%LOCALAPPDATA%\LightsOut\state.ini
%LOCALAPPDATA%\LightsOut\lightsout.log
```

## 配置

编辑 `lightsout.ini`，保存后下次启动生效：

| 键 | 默认值 | 说明 |
|---|---|---|
| `CpuMaxPercent` | `25` | 节能期间 CPU 最大性能百分比，5–100 |
| `PassiveCooling` | `true` | 是否设置为被动散热策略 |
| `DisableBoost` | `true` | 是否禁用 CPU 睿频/性能加速 |
| `KeepDisplayOn` | `true` | 黑屏期间是否保持显示器唤醒 |
| `RunFanHooks` | `true` | 是否运行风扇钩子脚本 |
| `FanQuietScript` | `fan-quiet.cmd` | 进入时执行的脚本，相对或绝对路径 |
| `FanRestoreScript` | `fan-restore.cmd` | 退出时执行的脚本 |
| `FanHookTimeoutSeconds` | `20` | 安静脚本最长等待时间，3–120 秒 |

如果 `CpuMaxPercent` 设得太低，系统会明显变慢；25 是“安静优先”的保守值。可以改成 40–50 获得更流畅的体验。

## 使用风扇钩子（可选）

默认情况下，把下面两个文件放在 `LightsOut.exe` 同目录并改名后才会生效：

```text
fan-quiet.cmd.example   -> fan-quiet.cmd
fan-restore.cmd.example -> fan-restore.cmd
```

脚本要求：

- 以管理员权限运行；
- 工作目录是 exe 所在目录；
- 退出码不重要，但建议成功返回 0；
- `fan-quiet.cmd` 超过 `FanHookTimeoutSeconds` 会被终止；
- 一定要实际测试 `fan-restore.cmd` 能恢复原设置。

示例：

```bat
@echo off
"C:\Program Files\Vendor\FanTool\FanTool.exe" --profile quiet
```

```bat
@echo off
"C:\Program Files\Vendor\FanTool\FanTool.exe" --profile default
```

如果风扇工具只有图形界面，可以用 AutoHotkey/厂商自带计划任务等方式包一层，再让钩子调用它。只放你信任的脚本：它们会以管理员权限执行。

## 异常与恢复

正常情况下按 `ESC` 就会恢复。以下情况程序会在下次启动时自动尝试恢复：

- 程序被任务管理器结束；
- 系统注销/关机打断了退出流程；
- 退出时某个 `powercfg` 操作失败。

如果黑屏已经消失但电源方案仍显示 “LightsOut Saver (temporary)”：

1. 双击 **`恢复.bat`**；
2. 或运行 `LightsOut.exe --restore`；
3. 仍失败时查看日志 `%LOCALAPPDATA%\LightsOut\lightsout.log`，并手动在“电源选项”里切回原方案。

`恢复.bat` 会读取状态文件，切回原方案、删除临时方案并执行风扇恢复脚本。

## 命令行 / 测试

```powershell
# 只测试电源方案创建、切换、恢复，不显示黑屏
.\LightsOut.exe --self-test

# 全流程测试：黑屏 3 秒后自动退出并恢复（可用于确认多屏覆盖）
.\LightsOut.exe --test 3

# 只测黑屏，不改电源方案
.\LightsOut.exe --test 3 --no-power

# 静默恢复（不弹提示框）
.\LightsOut.exe --restore --quiet
```

测试模式同样会修改电源方案，但会在倒计时结束后自动恢复。

## 重新编译

系统自带 .NET Framework 4.x，不需要安装 SDK：

```powershell
powershell -ExecutionPolicy Bypass -File .\build.ps1
```

编译器使用：

```
C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe
```

## 已知限制

- 这是一个“关灯遮罩”，**不是锁屏或安全工具**。`Ctrl+Alt+Del`、UAC 安全桌面、部分独占全屏游戏/显卡覆盖层可能显示在黑层之上。
- 需要管理员权限，因此每次启动都会弹 UAC。
- 黑屏只覆盖启动时存在的显示器。中途插入新显示器时，按 `ESC` 退出后重新启动即可。
- 风扇降速是“降热后的间接结果”，取决于 BIOS/厂商风扇曲线，可能不会立刻发生。
- 如果显示器使用 HDR/OLED，纯黑画面仍然会点亮面板，只是显示黑色；不会关闭背光。
- 程序不会修改 BIOS、不会刷写 EC、不会直接写风扇寄存器。

## 已验证环境

- Windows 11 专业版 23H2（Build 22631）
- 双显示器（1920×1080 + 1920×1080，副屏纵向偏移）
- i9-14900KF / 技嘉 Z790 AORUS ELITE X WIFI7
- .NET Framework 4.8 自带编译器
