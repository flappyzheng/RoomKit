using System;
using Fantasy;
using Fantasy.Network;
using Fantasy.Tasks;

namespace RoomKit.Fantasy
{
    // 约定：
    // - Room Scene 的 type 为 "Room"，承载 NetSync 房间（外网帧 + 内网开局/关闭）；
    // - Game Scene 的 type 为 "Game"（或任意 type），挂 FantasyRoomDirectory；R2G_RoomClosedRequest 的处理器
    //   用不带参数的 [Message] 注册到所有 Scene，因此不强依赖 Game 的 type 叫什么。
    //
    // 注意：处理器必须直接继承 Fantasy 的处理器基类（中间不能夹自定义基类），否则源码生成器不注册。

    /// <summary>客户端进房验票：C2R_JoinRoomRequest。</summary>
    [Message("Room")]
    public sealed class C2R_JoinRoomRequestHandler : MessageRPC<C2R_JoinRoomRequest, R2C_JoinRoomResponse>
    {
        protected override async FTask Run(Session session, C2R_JoinRoomRequest request, R2C_JoinRoomResponse response, Action reply)
        {
            var host = session.Scene?.GetComponent<FantasyRoomHost>();
            if (host == null)
            {
                response.ErrorCode = RoomErrorCode.RoomUnavailable;
                await FTask.CompletedTask;
                return;
            }

            response.ErrorCode = host.Join(session, request.Ticket, out var tickMs);
            response.TickMs = tickMs;
            await FTask.CompletedTask;
        }
    }

    /// <summary>客户端 → 服务端 NetSync 帧：C2R_RoomFrame。</summary>
    [Message("Room")]
    public sealed class C2R_RoomFrameHandler : Message<C2R_RoomFrame>
    {
        protected override async FTask Run(Session session, C2R_RoomFrame message)
        {
            session.Scene?.GetComponent<FantasyRoomHost>()?.HandleFrame(session, message.Payload);
            await FTask.CompletedTask;
        }
    }

    /// <summary>Game → Room：开局一局。</summary>
    [Message("Room")]
    public sealed class G2R_CreateRoomRequestHandler : PeerRPC<Scene, G2R_CreateRoomRequest, R2G_CreateRoomResponse>
    {
        protected override async FTask Run(Scene scene, G2R_CreateRoomRequest request, R2G_CreateRoomResponse response, Action reply)
        {
            var host = scene.GetComponent<FantasyRoomHost>();
            if (host == null)
            {
                response.ErrorCode = RoomErrorCode.RoomUnavailable;
                await FTask.CompletedTask;
                return;
            }

            response.ErrorCode = host.StartRoom(
                request.RoomId,
                (RoomSyncMode)request.SyncMode,
                request.TickMs,
                request.Seed,
                request.StartPayload,
                request.MaxPlayers,
                request.PlayerIds,
                request.FromSceneId);
            await FTask.CompletedTask;
        }
    }

    /// <summary>Game → Room：强制关闭房间。</summary>
    [Message("Room")]
    public sealed class G2R_CloseRoomRequestHandler : PeerRPC<Scene, G2R_CloseRoomRequest, R2G_CloseRoomResponse>
    {
        protected override async FTask Run(Scene scene, G2R_CloseRoomRequest request, R2G_CloseRoomResponse response, Action reply)
        {
            var host = scene.GetComponent<FantasyRoomHost>();
            response.ErrorCode = host == null
                ? RoomErrorCode.RoomUnavailable
                : host.CloseRoom(request.RoomId, (RoomEndReason)request.Reason);
            await FTask.CompletedTask;
        }
    }

    /// <summary>Room → Game：Room Scene 启动注册 / 周期心跳，Game 维护租约与动态槽位。</summary>
    [Message]
    public sealed class R2G_RoomSceneHeartbeatRequestHandler : PeerRPC<Scene, R2G_RoomSceneHeartbeatRequest, G2R_RoomSceneHeartbeatResponse>
    {
        protected override async FTask Run(Scene scene, R2G_RoomSceneHeartbeatRequest request, G2R_RoomSceneHeartbeatResponse response, Action reply)
        {
            var directory = scene.GetComponent<FantasyRoomDirectory>();
            response.ErrorCode = directory == null
                ? RoomErrorCode.RoomUnavailable
                : directory.HandleSceneHeartbeat(
                    request.SceneId,
                    request.SceneType,
                    (RoomSyncMode)request.SyncMode,
                    request.Capacity,
                    request.ActiveRooms,
                    request.Version);
            await FTask.CompletedTask;
        }
    }

    /// <summary>Room → Game：房间结束，回收槽位（注册到所有 Scene，按所在 Scene 上的 FantasyRoomDirectory 处理）。</summary>
    [Message]
    public sealed class R2G_RoomClosedRequestHandler : PeerRPC<Scene, R2G_RoomClosedRequest, G2R_RoomClosedResponse>
    {
        protected override async FTask Run(Scene scene, R2G_RoomClosedRequest request, G2R_RoomClosedResponse response, Action reply)
        {
            scene.GetComponent<FantasyRoomDirectory>()?.HandleRoomClosed(
                request.RoomId,
                (RoomEndReason)request.Reason,
                request.ResultPayload);
            await FTask.CompletedTask;
        }
    }
}
