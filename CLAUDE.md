# airWindows — CLAUDE.md



## Project Overview



为 Apple AirPods 在 Windows 平台提供类似苹果全家桶的"无缝切换"体验。通过系统级音频状态监听 + 蓝牙调度实现"曲线救国"。



**Core Mechanism (Route A):**

1. `IAudioSessionEvents` 监听 Windows 音频会话状态

2. 有音频时自动通过 `BluetoothSetServiceState` 连接 AirPods

3. 无音频 N 秒后自动断开，释放 BLE 侧信道，让 iPhone 接管



**Target:** Windows 10 22H2+ / Windows 11, AirPods (H1/H2 chip)



## Tech Stack



| Layer | Technology | Purpose |

|---|---|---|

| Core Daemon | C# .NET 9 | BackgroundService 常驻进程 |

| Audio API | NAudio 2.2.1 | 包装 Core Audio COM 接口 |

| Bluetooth (经典) | P/Invoke `bthprops.cpl` | A2DP/HFP 服务切换 |

| Bluetooth (BLE) | WinRT `Windows.Devices.Bluetooth` | BLE 侧信道释放 |

| Config | `System.Text.Json` | `%APPDATA%\airWindows\config.json` |

| CLI | 纯 C# top-level statements | 单二进制多入口点 |

| GUI (Phase 3) | WPF / WinUI 3 | 纯 C# / XAML |



**NuGet 依赖:** `NAudio` 2.2.1, `Microsoft.Extensions.Hosting` 9.0



### Classic Bluetooth Service GUIDs (Mandatory)



连接/断开 AirPods 时**必须严格使用**以下标准 GUID，不得使用任何非标准变体：



| Service | GUID | 用途 |

|---|---|---|

| A2DP (Audio Sink) | `{0000110B-0000-1000-8000-00805F9B34FB}` | 立体声音频播放 |

| HFP (Handsfree) | `{0000111E-0000-1000-8000-00805F9B34FB}` | 免提通话/麦克风 |



这两个 GUID 定义在 [BluetoothController.cs](src/airWindows/Core/BluetoothController.cs) 的 `A2dpGuid` 和 `HfpGuid` 静态字段中，传入 `BluetoothSetServiceState` 的 `pGuidService` 参数。



## Project Structure



```

airWindows/

├── airWindows.sln

└── src/airWindows/

    ├── airWindows.csproj        # net9.0-windows10.0.19041.0, PublishSingleFile

    ├── app.manifest             # Win10 API 兼容声明

    ├── Program.cs               # CLI 入口 (daemon/list/config/connect/disconnect/status)

    └── Core/

        ├── BluetoothController.cs   # WinRT + P/Invoke 混合蓝牙控制

        ├── AudioMonitor.cs          # NAudio IAudioSessionEvents 音频监听

        ├── ConfigManager.cs         # System.Text.Json 配置热加载

        ├── StateMachine.cs          # 守护进程状态机

        └── DaemonService.cs         # BackgroundService 编排器

```



## Architecture — Event Flow



```

┌──────────────┐    AudioStateChanged    ┌──────────────┐

│ AudioMonitor │ ───────────────────────→│  DaemonService│

│ (NAudio)     │                         │  (编排器)     │

│              │                         │              │

│ - Session    │                         │ - StateMachine│

│   Events     │                         │ - Cooldown   │

│ - Peak Meter│                         │   Timer      │

│ - Device     │                         │ - IPC (TODO) │

│   Notify     │                         └──────┬───────┘

└──────────────┘                                │

                                                │ ProcessEvent

                                        ┌───────▼──────┐

                                        │ StateMachine │

                                        │              │

                                        │ Idle→Connect │

                                        │  ing→Active  │

                                        │ →Cooldown    │

                                        │ →Disconnect  │

                                        │ →Idle        │

                                        └──────┬───────┘

                                               │

                                    ┌──────────▼──────────┐

                                    │ BluetoothController │

                                    │                     │

                                    │ P/Invoke:           │

                                    │  BluetoothSetService│

                                    │  State(A2DP/HFP)    │

                                    │                     │

                                    │ WinRT:              │

                                    │  BluetoothLEDevice  │

                                    │  .Dispose() (BLE)   │

                                    └─────────────────────┘

```



## Key Design Decisions & Pitfalls (CRITICAL FOR CODING)



### 1. Bluetooth Service GUIDs 必须硬编码 (Anti-Hallucination)



调用 `BluetoothSetServiceState` 时，**必须严格使用**以下经典蓝牙标准 GUID，切勿让 AI 自由发挥或编造变体：



| Service | GUID | 用途 |

|---|---|---|

| A2DP (Audio Sink) | `{0000110B-0000-1000-8000-00805F9B34FB}` | 立体声音频播放 |

| HFP (Handsfree) | `{0000111E-0000-1000-8000-00805F9B34FB}` | 免提通话/麦克风 |



这两个 GUID 定义在 [BluetoothController.cs](src/airWindows/Core/BluetoothController.cs) 的 `A2dpGuid` 和 `HfpGuid` 只读静态字段中。



**为什么用 P/Invoke 而不是纯 WinRT：** WinRT `Windows.Devices.Bluetooth.BluetoothDevice` **不暴露** A2DP/HFP 经典蓝牙服务控制。`BluetoothSetServiceState`（来自 `bthprops.cpl`）是 Windows 设置 App 自身使用的唯一可靠 API。



### 2. BLE 侧信道释放与 GC 强制回收 (Fatal Pitfall)



仅禁用 A2DP/HFP 不够。AirPods 的 AAP 协议通过 L2CAP PSM `0x1001` 维持一条独立的 BLE 链路，即使经典蓝牙音频已断开，该 BLE 链路仍保持活跃，导致 iPhone 的 Continuity BLE 广播无法触发重新接管。



**强制释放步骤（缺一不可）：**



```csharp

// Step 1: 获取 BLE 设备对象

var bleDevice = await BluetoothLEDevice.FromBluetoothAddressAsync(address);



// Step 2: Dispose 触发 GATT 客户端关闭 → BLE 链路断开

bleDevice.Dispose();



// Step 3 (关键警告): WinRT COM 缓存会延迟 BLE 句柄的实际释放。

// 必须强制 GC 回收，否则 iPhone 无法在秒级内自动接管。

GC.Collect();

GC.WaitForPendingFinalizers();

```



**若无 `GC.Collect() + GC.WaitForPendingFinalizers()`**，Windows 蓝牙栈可能在 Dispose 后仍持有 BLE 连接数秒至数十秒，导致"断开 PC 但手机无法自动连回"的体验缺陷。



### 3. MAC 地址解析与端序 (Data Consistency)



配置中的 MAC 字符串（如 `"A1:B2:C3:D4:E5:F6"`）**不能**直接传入任何 API。必须统一转换为 `ulong` (`UInt64`) 并确保端序正确：



| API 层 | 接口 | 地址类型 | 来源 |

|---|---|---|---|

| Win32 P/Invoke | `BLUETOOTH_DEVICE_INFO.Address.ullLong` | `ulong` | 移除冒号/连字符后解析 |

| WinRT BLE | `BluetoothLEDevice.FromBluetoothAddressAsync(ulong)` | `ulong` | 同上，完全一致 |



**转换规范：** 统一使用 `BluetoothController.MacToUlonglong()` 和 `BluetoothController.MacToString()` 两个静态方法，禁止在各处分散实现。确保 48-bit 蓝牙地址在 Win32 P/Invoke 层和 WinRT BLE 层使用**完全一致的值**。



### 4. 彻底的全局音频与会话监听 (Edge Cases)



#### 4a. 短音频防抖 (Debounce) — UX 关键

系统提示音、通知音等短于 **1.5 秒**的音频流直接忽略，防止频繁打断手机端正在播放的内容。实现方式：`OnStateChanged(Active)` 触发后启动 1.5s 计时器，计时器到期时音频仍活跃才认定为真正的音频活动。



#### 4b. 新 Session 检测

Core Audio API 缺乏"新 session 创建"的全局回调。必须用周期性扫描（2s 间隔）补充 `IAudioSessionEvents` 的 per-session 注册。



#### 4c. 端点切换 (IMMNotificationClient)

当用户插拔 USB 麦克风、蓝牙耳机首次连接后音频端点上线、或手动切换系统默认音频输出端点时，**必须**通过 `IMMNotificationClient.OnDefaultDeviceChanged` 回调重新获取当前 `MMDevice` 并重新挂载所有 Session 监听。否则音频状态检测将在设备切换后**静默失效**。



#### 4d. 休眠/锁屏恢复 (SessionSwitch & PowerModeChanged)

`DaemonService` **必须**订阅以下系统事件，否则锁屏/休眠恢复后 COM 对象可能已失效：



```csharp

SystemEvents.SessionSwitch += (s, e) =>

{

    if (e.Reason == SessionSwitchReason.SessionLock)  /* 暂停监听 */;

    if (e.Reason == SessionSwitchReason.SessionUnlock) /* 重新初始化 COM */;

};

SystemEvents.PowerModeChanged += (s, e) =>

{

    if (e.Mode == PowerModes.Suspend) /* 暂停监听 */;

    if (e.Mode == PowerModes.Resume)  /* 重新初始化 COM 对象 */;

};

```



#### 4e. 用户会话限制

`IAudioSessionEvents` 是 per-user-session 的。**SYSTEM 服务无法访问用户音频**。守护进程通过 `IHost.Run()` 在交互式用户会话中运行，不能作为 Windows Service 部署。



### 5. API 容错与 COM 线程安全



#### 5a. Win32 重试机制

`BluetoothSetServiceState` 属于未文档化 API，偶尔会报 **Error 87** (`ERROR_INVALID_PARAMETER`)——即使参数正确。必须加入重试逻辑：



```csharp

for (int attempt = 0; attempt < 3; attempt++)

{

    uint err = NativeMethods.BluetoothSetServiceState(hRadio, ref devInfo, ref guid, flags);

    if (err == 0) return true;

    if (attempt < 2) await Task.Delay(500); // 500ms 后退避重试

}

```



#### 5b. COM 回调全局异常捕获

所有 COM 接口回调（`OnStateChanged`、`OnSessionDisconnected`、`OnDefaultDeviceChanged` 等）运行在**非托管线程池**。每个回调内部**必须**包裹顶层的 `try-catch(Exception)` 并记入日志，**绝不允许**异常穿透 COM 边界导致守护进程静默 Crash。



#### 5c. 结构体初始化 & 进程位宽

- `BLUETOOTH_DEVICE_INFO.dwSize` 在每次 `BluetoothFindNextDevice` 调用前**必须重新赋值**，这是 Windows 结构体版本控制机制，否则导致内存越界。

- 进程编译**固定为 `win-x64`**：`bthprops.cpl` 在 64 位 OS 上只接受 64 位调用者。`RuntimeIdentifier` 在 `.csproj` 中硬编码为 `win-x64`。



## CLI Commands



```

airwindows daemon               # 后台守护进程 (Ctrl+C 停止)

airwindows list                  # 列出已配对蓝牙音频设备

airwindows config                # 显示当前配置

airwindows config --mac <MAC>    # 设置目标 AirPods MAC

airwindows config --name <NAME>  # 设置设备显示名

airwindows config --cooldown <N> # 设置冷却秒数 (默认 10)

airwindows connect [MAC]         # 手动连接

airwindows disconnect            # 手动断开

airwindows status                # 查看状态

```



## Build & Run



```bash

# 还原

dotnet restore src/airWindows



# 开发运行

dotnet run --project src/airWindows -- list

dotnet run --project src/airWindows -- daemon



# 发布单文件 exe

dotnet publish src/airWindows -c Release -r win-x64 --self-contained -o publish

```



## Thread Safety



- `StateMachine._state`: `Interlocked` 原子操作

- `AudioMonitor._activeSessionCount`: lock (`_stateLock`)

- `ConfigManager`: lock (`_lock`)，支持热加载

- **COM callbacks** (`IAudioSessionEvents`, `IMMNotificationClient`): 运行在非托管线程池上。每个回调**必须**以 `try-catch(Exception)` 包裹全部逻辑，异常不得穿透 COM 边界

- **BLE Disconnect + GC**: `BluetoothLEDevice.Dispose()` 后必须调用 `GC.Collect()` + `GC.WaitForPendingFinalizers()` 强制释放 WinRT COM 缓存

- **Win32 Retry**: `BluetoothSetServiceState` 失败后 `Task.Delay(500)` 退避，最多 3 次

- **Debounce Timer**: `OnStateChanged(Active)` 启动 1.5s 防抖计时器，过滤系统提示音



## Phase Roadmap



| Phase | 周期 | 内容 |

|---|---|---|

| Phase 1 | Week 1-3 | MVP: daemon + CLI + 基本自动连接/断开 |

| Phase 2 | Week 4-7 | 延迟优化 (预连接启发式) + Route B 原型验证 |

| Phase 3 | Week 8-12 | WPF/WinUI 3 GUI + 系统托盘 |

| Phase 4 | Week 13-16 | 稳定性、兼容性矩阵、MSI 安装器 |



## Coding Conventions



- C# 12, nullable enabled, implicit usings

- 空接口方法不写注释，核心逻辑必须有 `PITFALL:` 前缀说明

- 类内部状态用 `lock` 保护，公开状态用 `Interlocked` 或只读属性

- 日志用 `ILogger<T>` 注入（daemon 内）或 `Console.WriteLine`（CLI 直接命令）

- `IDisposable` 实现用 `Dispose()` 清理非托管资源（COM 对象、P/Invoke handle）