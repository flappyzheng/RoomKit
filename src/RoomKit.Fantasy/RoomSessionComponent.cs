using Fantasy;
using Fantasy.Entitas;
using Fantasy.Network;

namespace RoomKit.Fantasy
{
    /// <summary>
    /// 挂在 Room Scene 的 Session 上，记录这条连接已加入哪个房间、NetSync 的 connId 与玩家 Id。
    /// 验票通过前不存在；断开时由 DestroySystem 通知 FantasyRoomHost。
    /// </summary>
    public sealed class RoomSessionComponent : Entity
    {
        public string RoomId = string.Empty;

        public int ConnId;

        public long PlayerId;
    }

    /// <summary>
    /// Fantasy 服务端 Session 没有断线事件：连接销毁组件时通知 FantasyRoomHost 摘掉连接。
    /// [Entity("Room")] 与约定 Scene type "Room" 一致。
    /// </summary>
    [Entity("Room")]
    public sealed class RoomSessionComponentDestroySystem : DestroySystem<RoomSessionComponent>
    {
        protected override void Destroy(RoomSessionComponent self)
        {
            var session = self.GetHost<Session>();
            var host = session?.Scene?.GetComponent<FantasyRoomHost>();
            host?.HandleSessionClosed(self.RoomId, self.ConnId, self.PlayerId);

            self.RoomId = string.Empty;
            self.ConnId = 0;
            self.PlayerId = 0;
        }
    }
}
