using System;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Fantasy;
using Fantasy.Assembly;
using Fantasy.Generated;
using Fantasy.Tasks;
using NetSync;
using RoomKit;
using RoomKit.Fantasy;

namespace RoomKit.Demo.Server
{
    public static class DemoShared
    {
        public const string TicketSecret = "roomkit-demo-secret";
        public const string RoomId = "demo-room";
        public const int RoomSceneId = 1;
        public const string RoomSceneType = "Room";

        /// <summary>演示用：Game 把签发的票据写到这个临时文件，客户端进程读取后直连 Room Scene。</summary>
        public static readonly string TicketFile = Path.Combine(Path.GetTempPath(), "roomkit-demo-ticket.txt");

        public static readonly RoomTicketCodec Tickets = new RoomTicketCodec(TicketSecret);
    }

    /// <summary>演示业务对象（纯 .NET，不使用 Unity NetworkBehaviour；本示例未引用 NetSync 源生成器，走反射路径）。</summary>
    public sealed class DemoNetBehaviour
    {
        [SyncVar] public int Counter;

        [SyncVar] public string LastCommand = string.Empty;

        [Command]
        public void CmdHello(string text)
        {
            LastCommand = text;
        }
    }

    /// <summary>业务房间逻辑：每 0.25 秒递增一次 Counter；达到 6 时主动结束房间，验证结束通知与槽位回收。</summary>
    public sealed class DemoRoomGame : IRoomGame, IRoomGameTick
    {
        private DemoNetBehaviour _behaviour = new DemoNetBehaviour();
        private double _acc;

        public void OnRoomStarted(RoomRuntime room, RoomStartInfo info)
        {
            _behaviour = new DemoNetBehaviour();
            room.World.RegisterSceneObject(1, new object[] { _behaviour });
            Log.Info("[Demo] room started: " + info.RoomId + " tick=" + info.TickMs + "ms");
        }

        public void OnRoomTick(RoomRuntime room, double deltaSeconds)
        {
            // 演示：等有客户端加入后才开始计时，避免房间在客户端连上之前就打完结束
            if (room.Transport.ConnectedClientCount == 0) return;
            _acc += deltaSeconds;
            if (_acc < 0.25) return;
            _acc = 0;
            _behaviour.Counter++;
            if (_behaviour.Counter >= 6)
            {
                room.End(RoomEndReason.Completed, Encoding.UTF8.GetBytes("demo-result"));
            }
        }

        public void OnRoomEnded(RoomRuntime room, RoomEndInfo info)
        {
            Log.Info("[Demo] room ended: " + info.RoomId + " reason=" + info.Reason);
        }
    }

    public sealed class DemoRoomFactory : IRoomGameFactory
    {
        public IRoomGame Create(RoomStartInfo info) => new DemoRoomGame();
    }

    /// <summary>
    /// Room Scene 业务接入：自己写 SceneLifecycle，加 FantasyRoomHost 组件并 Initialize。
    /// 开局由 Game 场景的 FantasyRoomDirectory 发 G2R_CreateRoomRequest 触发。
    /// </summary>
    [Collectible("Room")]
    public sealed class DemoRoomSceneLifecycle : SceneLifecycle
    {
        protected override async FTask OnCreate(Scene scene)
        {
            var host = scene.GetOrAddComponent<FantasyRoomHost>();
            host.Initialize(scene, new DemoRoomFactory(), DemoShared.Tickets, maxRooms: 1, tickGranularityMs: 10,
                syncMode: RoomSyncMode.StateSync, gameSceneType: "Game", heartbeatIntervalMs: 3000, version: "demo-1");
            Log.Info("[Demo] Room Scene ready sceneId=" + scene.SceneConfigId);
            await FTask.CompletedTask;
        }

        protected override async FTask OnDestroy(Scene scene)
        {
            scene.GetComponent<FantasyRoomHost>()?.Shutdown();
            await FTask.CompletedTask;
        }
    }

    /// <summary>
    /// Game Scene（分房中心）接入：挂 FantasyRoomDirectory，登记 Room 槽位，分配一局并输出票据。
    /// 并订阅 RoomClosed，验证房间结束回推后槽位被回收。
    /// </summary>
    [Collectible("Game")]
    public sealed class DemoGameSceneLifecycle : SceneLifecycle
    {
        protected override async FTask OnCreate(Scene scene)
        {
            var directory = scene.GetOrAddComponent<FantasyRoomDirectory>();
            directory.Initialize(scene, DemoShared.Tickets);
            // 状态同步：一 Scene 一局 → 每个 Room Scene 1 个槽位
            directory.RegisterScenes(DemoShared.RoomSceneType, RoomSyncMode.StateSync, capacityPerScene: 1);
            directory.RoomClosed += (_, ev) =>
            {
                var idle = directory.Directory.Count(RoomSyncMode.StateSync, RoomSlotState.Idle);
                Log.Info($"[Demo] Game 收到房间结束 room={ev.RoomId} reason={ev.Reason} idleSlots={idle}");
            };

            var result = await directory.AllocateAsync(
                RoomSyncMode.StateSync,
                DemoShared.RoomId,
                new long[] { 1, 2 },
                seed: 12345,
                tickMs: 50,
                startPayload: null,
                maxPlayers: 2);

            if (!result.Ok || result.Allocation == null)
            {
                Log.Error($"[Demo] Allocate 失败 code={result.ErrorCode} msg={result.Message}");
                await FTask.CompletedTask;
                return;
            }

            var allocation = result.Allocation;
            File.WriteAllText(DemoShared.TicketFile, allocation.Tickets[0]);
            Log.Info($"[Demo] Allocate ok host={allocation.Host} port={allocation.Port} protocol={allocation.Protocol} mode={allocation.SyncMode} tickets={allocation.Tickets.Length}");
            await FTask.CompletedTask;
        }
    }

    public static class Program
    {
        public static async Task<int> Main(string[] args)
        {
            // 每个程序集都要初始化一次；RoomKit.Fantasy 的处理器、协议与实体系统注册在这里面
            await new RoomKit_Fantasy_AssemblyInitializer().Initialize();
            await new RoomKit_Demo_Server_AssemblyInitializer().Initialize();

            try
            {
                if (File.Exists(DemoShared.TicketFile)) File.Delete(DemoShared.TicketFile);
            }
            catch (Exception)
            {
                // ignore
            }

            using var shutdown = new CancellationTokenSource();
            Console.CancelKeyPress += (_, e) =>
            {
                e.Cancel = true;
                shutdown.Cancel();
            };

            Host.Run(Array.Empty<string>(), shutdown);
            return 0;
        }
    }
}
