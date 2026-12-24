using System;
using Fantasy;
using Fantasy.Network;
using Fantasy.Tasks;

namespace RoomKit.Fantasy
{
    // 分房中心（Game Scene）侧的内网处理器。
    // 单独成文件：Game 侧业务（Hotfix）只链接 FantasyRoomDirectory + 本文件，不引入 RoomKit 的 NetSync 依赖。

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
