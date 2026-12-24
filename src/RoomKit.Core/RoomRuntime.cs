#nullable enable
using System;
using System.Collections.Generic;
using NetSync;

namespace RoomKit
{
    /// <summary>开局参数：由 Game 通过 CreateRoom 下发，原样交给业务工厂。</summary>
    public sealed class RoomStartInfo
    {
        public string RoomId { get; set; } = string.Empty;

        public RoomSyncMode SyncMode { get; set; }

        public int TickMs { get; set; } = 50;

        public long Seed { get; set; }

        public int MaxPlayers { get; set; }

        public IReadOnlyList<long> PlayerIds { get; set; } = Array.Empty<long>();

        /// <summary>业务自定义开局载荷（不透明字节）。</summary>
        public byte[]? StartPayload { get; set; }

        public string SceneType { get; set; } = string.Empty;

        public uint SceneId { get; set; }
    }

    public sealed class RoomEndInfo
    {
        public string RoomId { get; set; } = string.Empty;

        public RoomEndReason Reason { get; set; }

        /// <summary>业务自定义结算/结束载荷（不透明字节）。</summary>
        public byte[]? ResultPayload { get; set; }
    }

    /// <summary>业务房间逻辑钩子：在 RoomRuntime 所在线程（服务器上即房间 Scene 线程）上调用。</summary>
    public interface IRoomGame
    {
        /// <summary>房间已 StartServer：在这里往 room.World 注册场景对象/初始化权威状态。</summary>
        void OnRoomStarted(RoomRuntime room, RoomStartInfo info);

        /// <summary>房间结束（Stop 之前触发）。可在这里做业务收尾；不要再调用 room.End。</summary>
        void OnRoomEnded(RoomRuntime room, RoomEndInfo info);
    }

    /// <summary>业务注入：按开局参数创建房间逻辑实例。</summary>
    public interface IRoomGameFactory
    {
        IRoomGame Create(RoomStartInfo info);
    }

    /// <summary>
    /// 可选：业务固定节奏逻辑钩子。每次 RoomRuntime.Tick 先调用 OnRoomTick（业务改状态），
    /// 再调用 NetWorld.Tick（收包派发 + SyncVar 同步检查），因此本 tick 改的 [SyncVar] 会在同一 tick 下发。
    /// 抛异常会被 Fantasy 宿主捕获并结束房间（Fault）。
    /// </summary>
    public interface IRoomGameTick
    {
        void OnRoomTick(RoomRuntime room, double deltaSeconds);
    }

    /// <summary>
    /// 可选：World.Tick 之后执行的后置钩子。用于网络层收包/同步检查之后的业务推进
    /// （例如帧同步转发器在主循环末尾 Tick）。
    /// </summary>
    public interface IRoomGamePostTick
    {
        void OnRoomPostTick(RoomRuntime room, double deltaSeconds);
    }

    /// <summary>
    /// 可选：玩家连接生命周期钩子（验票入房 / 断线重连 / 连接断开）。
    /// connId 为 NetSync 连接号；断线重连成功时玩家身份不变、connId 更新。
    /// </summary>
    public interface IRoomGameSession
    {
        void OnPlayerJoined(RoomRuntime room, int connId, long playerId, int seat);

        void OnPlayerReconnected(RoomRuntime room, int oldConnId, int newConnId, long playerId, int seat);

        void OnPlayerLeft(RoomRuntime room, int connId, long playerId);
    }

    /// <summary>
    /// 一局房间的运行时：NetSync NetWorld + ChannelNetTransport + Tick 驱动。
    /// 本身不依赖任何服务器框架；Fantasy 宿主负责把 Session 字节送进 AttachClient/Receive。
    /// </summary>
    public sealed class RoomRuntime
    {
        public NetWorld World { get; } = new NetWorld();

        public ChannelNetTransport Transport { get; } = new ChannelNetTransport();

        public RoomStartInfo Info { get; }

        public bool IsRunning { get; private set; }

        public bool IsEnded { get; private set; }

        public IRoomGame? Game { get; private set; }

        /// <summary>业务可挂任意状态对象。</summary>
        public object? Tag { get; set; }

        /// <summary>房间结束事件（在 End 内部、World.Stop 之后触发）。</summary>
        public event Action<RoomRuntime, RoomEndInfo>? Ended;

        public RoomRuntime(RoomStartInfo info)
        {
            Info = info ?? throw new ArgumentNullException(nameof(info));
            if (string.IsNullOrEmpty(Info.RoomId)) throw new ArgumentException("RoomId 不能为空", nameof(info));
            if (Info.TickMs <= 0) Info.TickMs = 50;
        }

        /// <summary>以纯服务端模式启动 NetSync 世界，并调用业务工厂的 OnRoomStarted。</summary>
        public void Start(IRoomGameFactory factory)
        {
            if (IsRunning || IsEnded) throw new InvalidOperationException("房间生命周期状态不允许重复 Start");
            if (factory == null) throw new ArgumentNullException(nameof(factory));

            World.StartServer(Transport, 0);
            IsRunning = true;
            try
            {
                Game = factory.Create(Info);
                Game?.OnRoomStarted(this, Info);
            }
            catch
            {
                IsRunning = false;
                try
                {
                    World.Stop();
                }
                catch (Exception)
                {
                    // ignore cleanup errors; original exception is more important
                }

                Game = null;
                throw;
            }
        }

        /// <summary>附着一条已验票的客户端通道，返回 NetSync connId；连接事件在下一次 Tick/Poll 派发。</summary>
        public int AttachClient(IByteChannel channel, object? tag = null)
        {
            return Transport.AttachClient(channel, tag);
        }

        /// <summary>收到一条客户端同步帧（入队，下一次 Tick 派发）。</summary>
        public void Receive(int connId, byte[]? payload)
        {
            Transport.Receive(connId, payload);
        }

        /// <summary>客户端断开（入队，下一次 Tick 派发）。</summary>
        public void DetachClient(int connId)
        {
            Transport.NotifyClientDisconnected(connId);
        }

        /// <summary>推进房间：业务固定节奏逻辑 → 收包派发 + NetSync 同步检查。由宿主定时器/主循环调用。</summary>
        public void Tick(double deltaSeconds)
        {
            if (!IsRunning || IsEnded) return;
            if (deltaSeconds < 0) deltaSeconds = 0;
            if (Game is IRoomGameTick tickable)
            {
                tickable.OnRoomTick(this, deltaSeconds);
            }

            if (!IsRunning || IsEnded) return;
            World.Tick(deltaSeconds);

            if (!IsRunning || IsEnded) return;
            if (Game is IRoomGamePostTick postTick)
            {
                postTick.OnRoomPostTick(this, deltaSeconds);
            }
        }

        /// <summary>结束房间（幂等）：通知业务 → 停止 NetSync 世界 → 触发 Ended。</summary>
        public void End(RoomEndReason reason = RoomEndReason.Completed, byte[]? resultPayload = null)
        {
            if (!IsRunning || IsEnded) return;
            IsEnded = true;
            IsRunning = false;

            var end = new RoomEndInfo
            {
                RoomId = Info.RoomId,
                Reason = reason,
                ResultPayload = resultPayload,
            };

            try
            {
                Game?.OnRoomEnded(this, end);
            }
            catch (Exception e)
            {
                NetLog.Warning("RoomRuntime.OnRoomEnded 异常 room=" + Info.RoomId + ": " + e.Message);
            }

            try
            {
                World.Stop();
            }
            catch (Exception e)
            {
                NetLog.Warning("RoomRuntime.World.Stop 异常 room=" + Info.RoomId + ": " + e.Message);
            }

            try
            {
                Ended?.Invoke(this, end);
            }
            catch (Exception e)
            {
                NetLog.Warning("RoomRuntime.Ended 回调异常 room=" + Info.RoomId + ": " + e.Message);
            }
        }
    }
}
