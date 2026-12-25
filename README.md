# RoomKit

Fantasy-Next 与 NetSync 之间的**房间管理与胶水层**：把「房间槽位管理 + 票据 + 客户端直连 Room Scene + NetSync 传输适配」抽成独立仓库，供多个游戏项目复用。

- **NetSync 保持独立**：NetSync 内核不依赖 Fantasy，也不需要改；RoomKit 通过 `NetSync.INetTransport` 接入。
- **Fantasy-Next 保持独立**：Fantasy 不感知 NetSync；所有 Fantasy 相关代码都隔离在 `RoomKit.Fantasy` / `RoomKit.Fantasy.Client` 两个适配包里。
- **RoomKit.Core 框架无关**：纯 `netstandard2.1`，不引用 `Fantasy.*` / `UnityEngine`，只依赖 `NetSync.Core`；换服务器框架时 Core 不变，只重写适配包。

## 1. 架构

```
┌──────────────────────────── 游戏业务（不在本仓库） ────────────────────────────┐
│ 匹配规则 / 排位奖励 / 玩法协议 / BattleServerHost / IRoomGame 实现              │
└───────────────────────────────────┬────────────────────────────────────────────┘
                                    │ 引用
┌───────────────────────────────────▼────────────────────────────────────────────┐
│ RoomKit                                                                         │
│                                                                                 │
│  RoomKit.Core（netstandard2.1，无框架依赖）                                      │
│   ├─ RoomTicketCodec        HMAC-SHA256 房间票据签发/验签                        │
│   ├─ RoomDirectory          房间槽位状态机（Idle→Reserved→Occupied→Idle/Faulted）│
│   ├─ ChannelNetTransport    把 IByteChannel 桥接成 NetSync INetTransport          │
│   └─ RoomRuntime            NetWorld + ChannelNetTransport + Tick/生命周期        │
│                                                                                 │
│  RoomKit.Fantasy（net10.0，Fantasy-Next.Server 服务端胶水）                      │
│   ├─ FantasyRoomDirectory   挂在 Game Scene：选槽位、调 Room 开局、签票、回收槽位 │
│   ├─ FantasyRoomHost        挂在 Room Scene：验票入房、帧转发、Tick 驱动、结束回收 │
│   ├─ 协议（proto/ + 生成码）C2R_JoinRoom / C2R_RoomFrame / R2C_RoomFrame ...     │
│   └─ 处理器 / Session 断线组件（Entity DestroySystem）                           │
│                                                                                 │
│  RoomKit.Fantasy.Client（net10.0，Fantasy-Next.DotNet 客户端胶水）               │
│   └─ FantasyRoomClient      Session.Connect → C2R_JoinRoom 验票 → NetWorld 客户端 │
└───────────────────────────────────┬────────────────────────────────────────────┘
              │ 依赖                  │ 依赖
      ┌───────▼────────┐      ┌───────▼────────┐
      │ Fantasy-Next   │      │ NetSync        │（git submodule: external/NetSync）
      └────────────────┘      └────────────────┘
```

### 路由形态（客户端直连 Room Scene，不经 Gate 转发）

```
客户端 ──登录/匹配──► Gate ──内网──► Game（FantasyRoomDirectory）
   │                                      │
   │  分配结果：host:port + protocol + 票据  │  PeerMessenger: G2R_CreateRoomRequest
   │◄─────────────────────────────────────┤
   │                                      ▼
   └──直连 outer 端口──► Room Scene（FantasyRoomHost → RoomRuntime → NetWorld）
        一连接一条 Fantasy Session，NetSync 帧包在 C2R_RoomFrame / R2C_RoomFrame 里
```

- 战斗包**不经过 Gate 转发**，少一跳、少一遍序列化。
- 每个 Room Scene 在 `Fantasy.jsonc` 里配置自己的 `outer`（TCP / KCP / WebSocket）和 `innerPort`；客户端从 Game 拿到的地址就是 `machine.outerIP : scene.outer.port`。
- 房间结束后 Room Scene 下发 `R2C_RoomClosed`，并通过内网 `R2G_RoomClosedRequest` 通知 Game 回收槽位（Game 侧触发 `RoomClosed` 事件，业务可在这里做结算）。

### 房间粒度

| 同步模式 | 推荐粒度 | 配置 | 说明 |
|---|---|---|---|
| 状态同步 `RoomSyncMode.StateSync` | **一 Scene 一局** | `RegisterScenes(type, StateSync, capacityPerScene: 1)`，`FantasyRoomHost.MaxRooms = 1` | 权威逻辑重、要隔离；空槽位 = 一个空闲 Room Scene |
| 帧同步 `RoomSyncMode.FrameSync` | **一 Scene 多局** | `RegisterScenes(type, FrameSync, capacityPerScene: N)`，`MaxRooms = N` | 服务端只做定序/广播/帧日志，轻量；按压测定 N |
| 帧同步校验（重放复算等） | 以后按需独立 Scene/进程 | — | 不要放在帧同步 Room Scene 的线程上等结果，用单向消息投递 |

### 边界：什么进 RoomKit，什么留业务

| RoomKit（通用） | 业务（不进本仓库） |
|---|---|
| 房间槽位池（状态同步 1 槽/Scene；帧同步 N 槽/Scene） | 匹配规则、段位、地图/模式选择 |
| 票据签发/本地验签（HMAC，可换密钥/时钟） | 票据里的业务身份含义 |
| Room Scene 宿主：开局创建 `NetWorld`、Tick、结束清理与槽位复用 | 房间内核（`BattleServerHost` / `GameRoom`）与玩法 `.proto` |
| `FantasySession ↔ INetTransport` 适配、connId 映射、断线处理 | 进房后发什么 `[Command]`、同步什么 `[SyncVar]` |
| 客户端进房器：连接 → 票据 → 启动 NetSync 客户端 | 大厅 UI、结算发奖、降级本地 AI 单机策略 |

## 2. 仓库结构

```
RoomKit/
├─ proto/                         通用协议源（Fantasy ProtocolExport 格式）
│  ├─ Outer/Room.proto            Room Scene 外网协议（客户端直连）
│  ├─ Inner/RoomInner.proto       Game ↔ Room 内网协议
│  └─ RoamingType.conf
├─ src/
│  ├─ RoomKit.Core/               netstandard2.1，无框架依赖
│  ├─ RoomKit.Fantasy/            net10.0，Fantasy-Next.Server 服务端胶水
│  │  └─ Protocol/Server/         ProtocolExport 生成的服务端代码（不要手改）
│  └─ RoomKit.Fantasy.Client/     net10.0，Fantasy-Next.DotNet 客户端胶水
│     └─ Protocol/Client/         ProtocolExport 生成的客户端代码（不要手改）
├─ samples/
│  ├─ RoomKit.Demo.Server/        可运行示例：Game 分房 + Room 直连 + NetSync 同步 + 结束回推
│  └─ RoomKit.Demo.Client/        可运行示例客户端（FantasyRoomClient）
├─ tests/RoomKit.Core.Tests/      xunit：票据 / 槽位 / 通道适配 / NetWorld 端到端 / 多房间并存
├─ scripts/                       协议重新导出脚本
├─ external/NetSync/              git submodule（Net-Sync）
└─ RoomKit.sln
```

## 3. 协议

约定 **Scene type**：

| 约定 | 说明 |
|---|---|
| `Room` | 房间 Scene，承载 NetSync 房间；必须配 `outer`（TCP / KCP / WebSocket） |
| `Game` | 分房/管理 Scene（挂 `FantasyRoomDirectory`）；若项目用别的名字，改 `proto/Inner/RoomInner.proto` 首行的 `option (NetworkProtocol)` 后重新导出即可（`R2G_RoomClosedRequest` 的处理器用无参 `[Message]` 注册到所有 Scene，不依赖 Game 的 type 名） |

外网（`proto/Outer/Room.proto`）：

| 消息 | 方向 | 说明 |
|---|---|---|
| `C2R_JoinRoomRequest { string Ticket }` | C→S | 连接 Room Scene 后第一条消息，提交 Game 签发的票据；`ErrorCode` = `RoomErrorCode.*` |
| `R2C_JoinRoomResponse { int32 TickMs }` | S→C | 进房成功并返回房间 tick |
| `C2R_RoomFrame { bytes Payload }` | C→S | 一条不透明 NetSync 帧 |
| `R2C_RoomFrame { bytes Payload }` | S→C | 一条不透明 NetSync 帧 |
| `R2C_RoomClosed { int32 Reason }` | S→C | 房间结束通知（原因见 `RoomEndReason`），客户端收到后自行断开 |

内网（`proto/Inner/RoomInner.proto`）：

| 消息 | 方向 | 说明 |
|---|---|---|
| `G2R_CreateRoomRequest` | Game→Room | 开局一局（RoomId / SyncMode / TickMs / Seed / StartPayload / MaxPlayers / PlayerIds / FromSceneId） |
| `R2G_CreateRoomResponse` | Room→Game | 开局结果（ErrorCode） |
| `R2G_RoomClosedRequest` | Room→Game | 房间结束，回收槽位 + 触发业务事件 |
| `G2R_RoomClosedResponse` | Game→Room | 回执 |
| `G2R_CloseRoomRequest` / `R2G_CloseRoomResponse` | Game→Room | 主动关闭房间（排空/运维） |

错误码见 `src/RoomKit.Core/RoomTypes.cs` 的 `RoomErrorCode`（20001 起）。

## 4. 服务端接入步骤（Fantasy-Next）

### 4.1 协议

把 `proto/Outer/Room.proto`、`proto/Inner/RoomInner.proto` 同步到游戏的协议目录（或直接用本仓库已导出的生成码思路），用 Fantasy 官方 ProtocolExport 重新导出。需要改 Scene type 约定时修改 proto 首行 `option (NetworkProtocol)` 再导出：

```bash
# 本仓库已包含生成的协议码；只有改了 proto 才需要重跑
PROTOCOL_EXPORT_TOOL=/path/to/ProtocolExportTool ./scripts/export-protocol.sh
```

### 4.2 注册程序集（必须）

`RoomKit.Fantasy` 是一个独立程序集，它的协议、处理器、`[Entity("Room")]` 断线组件都靠源码生成器注册。**游戏入口必须在 `Host.Run` 前初始化本程序集的 Initializer**，否则进房/开局消息会静默无响应：

```csharp
await new RoomKit_Fantasy_AssemblyInitializer().Initialize();
```

### 4.3 Fantasy.jsonc

```jsonc
"machines": [
  {
    "id": 1,
    "outerIP": "203.0.113.10",      // 客户端直连用的地址（公网 IP）
    "outerBindIP": "0.0.0.0",
    "innerBindIP": "10.0.0.11",
    "processes": [
      {
        "id": 1,
        "scenes": [
          // 状态同步：一 Scene 一局
          { "id": 1001, "world": 1, "type": "Room", "startupOrder": 1, "innerPort": 11001, "outer": { "protocol": "KCP", "port": 21001 } },
          // 帧同步：一 Scene 多局（同一个端口，按 RoomId 复用）
          { "id": 1002, "world": 1, "type": "Room", "startupOrder": 2, "innerPort": 11002, "outer": { "protocol": "KCP", "port": 21002 } },
          // 分房中心
          { "id": 2001, "world": 1, "type": "Game", "startupOrder": 10, "innerPort": 11010 }
        ]
      }
    ]
  }
]
```

注意：
- 同一台机器上所有 Scene 的 `innerPort` 和 `outer.port` 不能重复；安全组放行对应端口段（KCP 是 UDP）。
- `outerIP` 必须是客户端可达地址；`innerBindIP` 多机时要写内网地址。
- 扩容 = 加 Room Scene / 进程 / 机器（Scene 列表运行时不能增删）。

### 4.4 Game Scene：挂 `FantasyRoomDirectory`

在游戏的 `Game` SceneLifecycle 里初始化并登记槽位：

```csharp
[Collectible("Game")]
public sealed class MyGameSceneLifecycle : SceneLifecycle
{
    protected override async FTask OnCreate(Scene scene)
    {
        var directory = scene.GetOrAddComponent<FantasyRoomDirectory>();
        directory.Initialize(scene, ticketCodec); // 与 Room Scene 共享密钥

        // 状态同步：每个 Room Scene 1 个槽位（一 Scene 一局）
        // 帧同步：capacityPerScene 按压测值传 N（一 Scene 多局）
        directory.RegisterScenes("Room", RoomSyncMode.StateSync, capacityPerScene: 1);
        directory.RegisterScenes("Room", RoomSyncMode.FrameSync, capacityPerScene: 8);

        // 房间结束（Room 回推 R2G_RoomClosedRequest）后触发，槽位已释放；可在这里做结算
        directory.RoomClosed += (_, e) =>
        {
            // e.RoomId / e.Reason / e.ResultPayload
        };

        await FTask.CompletedTask;
    }
}
```

匹配成功时分配一局（在 Game Scene 线程调用 `await`）：

```csharp
var result = await directory.AllocateAsync(
    RoomSyncMode.StateSync,
    roomId: Guid.NewGuid().ToString("N"),
    playerIds: new long[] { playerA, playerB },
    seed: 12345,
    tickMs: 50,
    startPayload: null,
    maxPlayers: 2);

if (!result.Ok)
{
    // result.ErrorCode == RoomErrorCode.NoCapacity → 排队 / 降级本地 AI 单机
    return;
}

var a = result.Allocation!;
// 把 a.Host / a.Port / a.Protocol / a.TickMs / a.Tickets[i] 下发给对应客户端
```

`AllocateAsync` 内部流程：选空槽（Reserved，带超时）→ `PeerMessenger.Call(G2R_CreateRoomRequest)` → 成功则 Occupied 并签发每人一张票据；失败自动释放/标记 Faulted，不泄漏槽位。

**动态容量 / 健康治理（P3）**：
- Game 侧 `Initialize(..., sceneLeaseTtlMs = 10_000, sweepIntervalMs = 1_000)` 会自动起巡检定时器：回收超时 Reserved 槽位；Room Scene 心跳超时则自动把该 Scene 全部槽位置为 `Faulted` 并触发 `SceneFaulted` 事件；
- Room Scene 启动后由 `FantasyRoomHost` 自动向 `Game Scene`（默认 type=`Game`）发送 `R2G_RoomSceneHeartbeatRequest` 注册/续约；Game 侧即使没有手工 `RegisterScenes`，也会按首次心跳的容量摘要自动补槽位；心跳恢复后自动 `RecoverScene` 并触发 `SceneOnline`；
- 心跳上报的容量/模式/地址与现有槽位不一致时会重建该 Scene 槽位（协议升级/扩容场景）；手工 `SweepExpired()` / `RecoverScene(sceneId)` / `CloseRoomAsync(roomId)` 仍保留用于运维与兜底。

### 4.5 Room Scene：挂 `FantasyRoomHost`

RoomKit **不会自动注册 `SceneLifecycle`**（Fantasy 每种 Scene 只能有一个 SceneLifecycle，避免和业务冲突），由业务自己写：

```csharp
[Collectible("Room")]
public sealed class MyRoomSceneLifecycle : SceneLifecycle
{
    protected override async FTask OnCreate(Scene scene)
    {
        var host = scene.GetOrAddComponent<FantasyRoomHost>();
        host.Initialize(
            scene,
            new MyRoomGameFactory(),   // IRoomGameFactory
            ticketCodec,               // 与 Game 相同的密钥
            maxRooms: 1,               // 状态同步一 Scene 一局；帧同步传 N（同时用于心跳容量上报）
            tickGranularityMs: 10,
            syncMode: RoomSyncMode.StateSync,
            gameSceneType: "Game",     // 向哪种 Scene type 上报心跳
            heartbeatIntervalMs: 3000, // 默认 3 秒；Game 默认租约 10 秒 → 断线 15 秒内自动 Faulted
            version: "1.0.0");         // 可选：业务版本/构建串
        await FTask.CompletedTask;
    }

    protected override async FTask OnDestroy(Scene scene)
    {
        scene.GetComponent<FantasyRoomHost>()?.Shutdown();
        await FTask.CompletedTask;
    }
}
```

业务房间逻辑实现 `IRoomGame`（可选 `IRoomGameTick` 做固定节奏逻辑）：

```csharp
public sealed class MyRoomGame : IRoomGame, IRoomGameTick
{
    private MyBattleNet _net = new MyBattleNet();

    public void OnRoomStarted(RoomRuntime room, RoomStartInfo info)
    {
        // 纯 .NET 侧：普通类 + [SyncVar]/[Command]/[ClientRpc]，不用 Unity NetworkBehaviour
        room.World.RegisterSceneObject(1, new object[] { _net });
    }

    public void OnRoomTick(RoomRuntime room, double deltaSeconds)
    {
        // 在 NetWorld.Tick 之前调用；这里改的 [SyncVar] 同一 tick 下发
    }

    public void OnRoomEnded(RoomRuntime room, RoomEndInfo info)
    {
        // 收尾；不要在这里再调 room.End
    }
}

public sealed class MyRoomGameFactory : IRoomGameFactory
{
    public IRoomGame Create(RoomStartInfo info) => new MyRoomGame();
}
```

业务要主动结束房间（胜负已定/超时/放弃）：

```csharp
room.End(RoomEndReason.Completed, resultPayload: myResultBytes);
```

`RoomRuntime.End` 会：业务 `OnRoomEnded` → `NetWorld.Stop()` → 触发 `Ended` → 宿主给客户端下发 `R2C_RoomClosed`、延迟 1 秒关闭 Session、向 Game 发 `R2G_RoomClosedRequest`（完成槽位回收）。

## 5. 客户端接入

### 5.1 .NET 客户端（本仓库已实现并有示例）

```csharp
await new RoomKit_Fantasy_Client_AssemblyInitializer().Initialize(); // 注册外网协议

var client = await FantasyRoomClient.ConnectAsync(
    allocation.Host,
    allocation.Port,
    allocation.Protocol,
    allocation.Tickets[myIndex]);

var behaviour = new MyBattleNet();
client.RegisterSceneObject(1, behaviour);   // netId 与服务器一致，必须在 Tick 前

// 每帧驱动（控制台循环 / WPF 定时器 / Unity Update）
client.Tick(deltaSeconds);
```

- `client.RoomClosed`：收到 `R2C_RoomClosed`（int，值同 `RoomEndReason`）。
- `client.Disconnected`：底层 Fantasy Session 断开原因。
- 验票失败抛 `RoomJoinException`（`ErrorCode` 为 `RoomErrorCode`）。
- `client.TickMs` 为房间推荐的 tick（可据此驱动帧节奏）。

### 5.2 Unity 客户端

`RoomKit.Fantasy.Client` 的 `FantasyRoomClient` 只用了 `Fantasy.Session` 的公共 API（`Connect` / `On<T>` / `Send` / `Call` / `Disconnected`），与 `com.fantasy.next.unity` 的接口一致。Unity 接入时把该文件放进引用 `com.fantasy.next.unity` 与 NetSync 的 asmdef，并在主线程：
- 用 `client.Tick(Time.unscaledDeltaTime)` 驱动；
- 协议生成码用 `ProtocolExport -o c:cs=...` 导出到 Unity 的协议程序集（`Assets/LocalScripts/NetworkProtocol` 同级做法），`RoomKit_Fantasy_Client_AssemblyInitializer` 需按 Unity 插件方式注册（或参照项目现有 Fantasy Unity 协议注册方式）。

> 说明：本仓库当前以 .NET 客户端完成编译与端到端验证；Unity UPM 包尚未单独封装（见 Roadmap）。

## 6. 运行示例与测试

前置：
- .NET 10 SDK（本机路径：`%LOCALAPPDATA%\Microsoft\dotnet\dotnet.exe`）
- 克隆时拉取 submodule：`git submodule update --init --recursive`

```bash
# 单元测试 + 端到端（NetSync 经 ChannelNetTransport）
dotnet test tests/RoomKit.Core.Tests/RoomKit.Core.Tests.csproj -c Release

# 可运行示例：先起服务端，再起客户端
dotnet run --project samples/RoomKit.Demo.Server -c Release
dotnet run --project samples/RoomKit.Demo.Client -c Release
# 客户端输出：[Demo.Client] OK counter=5 lastCommand=hello-room closedReason=0
# 服务端日志：Allocate ok → 房间开局 → 房间结束 → Game 收到房间结束 idleSlots=1
```

示例验证的完整链路：Game `AllocateAsync` → 内网 `G2R_CreateRoomRequest` → Room Scene 启动 NetSync 房间 → 签发/写入票据 → 客户端 `Session.Connect` 直连 Room Scene outer → `C2R_JoinRoomRequest` 验票 → SyncVar 推送 → 客户端 `[Command]` → 房间结束 `R2C_RoomClosed` → `R2G_RoomClosedRequest` → Game 回收槽位。

## 7. 设计与容量要点

- **NetSync 多实例**：`RoomKit.Core` 测试覆盖「同一进程两个 `RoomRuntime` 各自 NetWorld 互不干扰」。`NetWorld.Active` 仅 Unity 层使用，纯 .NET 服务端多房间可安全实例化（帧同步一 Scene 多局的基础）。
- **线程模型**：RoomKit 所有回调都在所属 Scene 线程执行。Room Scene 用 `Scene.TimerScheduler.RepeatedTimer(tickGranularityMs, ...)` 驱动 Tick，`delta` 按真实时间计算（最大 250ms 防跳变）；RoomRuntime 先调用业务 `OnRoomTick`，再调用 `NetWorld.Tick`。
- **单机起步**：可把 Gate/Game 与 Room 放在同一台机器的不同进程（`Fantasy.jsonc` 多 process + `-m Release -p N` 或 `-g <startupGroup>`），故障/GC 隔离更好。
- **槽位与扩容**：Scene 数量 = 并发上限（状态同步）或 上限 × N（帧同步）；满员返回 `NoCapacity`，可由业务决定排队或降级为客户端本地 AI 单机（`StartLocal`，不占服务器资源）。扩容是加 Scene/进程/机器 + 重新发布配置；接 `SceneDiscoveryLifecycle` 后可动态感知上下线。
- **灾难回收**：Room Scene 断开时 `AllocateAsync` 捕获 `PeerDisconnectedException` 并将该 Scene 全部槽位 `MarkSceneFaulted`；Room 正常结束回推 `R2G_RoomClosedRequest` 回收槽位；预留超时由 `ReclaimExpired` 兜底。Room Scene 进程被强杀时，Game 侧心跳租约默认 10 秒超时（`sceneLeaseTtlMs`），巡检自动把槽位置为 `Faulted` 并触发 `SceneFaulted`；Room 重启后心跳自动恢复槽位并触发 `SceneOnline`，Game 无需重启。
- **票据安全**：HMAC-SHA256，含 RoomId / PlayerId / Seat / SceneType / SceneId / SyncMode / 过期时间；Room Scene 本地验签不回问 Game；校验目标 Scene 防止跨 Scene 盗用。
- **消息大小**：Fantasy 默认单消息上限约 1MB，NetSync 单帧通常远小于此；NetSync 的 NetList/大数组会整包下发，需业务自行控制。

## 8. 当前限制与 Roadmap

- 仅约定 `Room` / `Game` 两个 Scene type（可改 proto 重新导出适配）；未实现运行时动态创建 Scene（受 Fantasy 限制）。
- 未提供 Unity UPM 包（`FantasyRoomClient` 可参考移植；协议客户端生成码已包含）。
- 断线重连：目前断线会从房间移除玩家（允许带新票据重新 Join）；完整的**对局中断线重连/追帧**需业务结合 NetSync 重连/快照机制实现。
- Room Scene 心跳/健康巡检已实现（租约表 + 自动 Faulted/Recovered + 动态槽位）；多 Game 中心/跨机房仲裁仍未实现，单 Game 内租约治理已覆盖。
- 帧同步服务端只做通用 NetSync 传输/帧通道承载与房间管理；重放校验/防作弊裁决建议放独立校验 Scene 或离线队列，不要在帧同步 Room Scene 线程上做重活。
- 授权代码生成（NetSync 源生成器零反射路径）在业务层引用 NetSync 源生成器即可，RoomKit 不限制业务是否 `partial`。

## 9. 致谢与依赖

- [Net-Sync](https://github.com/flappyzheng/Net-Sync)（`external/NetSync` submodule）
- [Fantasy-Next](https://github.com/qq362946/Fantasy)（NuGet `Fantasy-Next.Server` / `Fantasy-Next.DotNet` 1.0.5）

## Unity 客户端包（`UnityClient/`）

仓库根目录本身不是 UPM 包；供 Unity 工程复用的客户端适配放在 `UnityClient/`（UPM 包 `com.roomkit.framework`）：

- `Runtime/RoomKitRoomClient.cs`：`RoomKitRoomClient` / `IRoomProtocolAdapter` / `RoomJoinResult`，封装「Session.Connect → 验票进房 → 断线重连 / 结束清理」通用流程，协议通过 `IRoomProtocolAdapter` 由使用方注入（不依赖任何游戏的生成协议类型）；
- `Runtime/FantasyRoomNetTransport.cs`：`INetTransport` 实现，把 Room Scene 字节帧桥接成 NetSync 帧传输，发送端通过 `AttachSender` 注入；
- asmdef：`RoomKit.UnityClient`，引用 `NetSync` 与 `Fantasy-Next.Unity`；
- 接入：在 Unity 工程 `Packages/manifest.json` 添加 `"com.roomkit.framework": "file:../RoomKit/UnityClient"`（按实际相对路径），业务侧只需实现一个 `IRoomProtocolAdapter`（调用生成的 `C2R_JoinRoomRequest` / `C2R_RoomFrame` / 订阅 `R2C_RoomFrame` / `R2C_RoomClosed`）即可，例如 RollsRoyce 的 `BattleRoomKitClient.cs` 只保留约 100 行协议胶水。
