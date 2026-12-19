#nullable enable
using System;

namespace RoomKit
{
    /// <summary>房间使用的同步模式。由 Game 在分房时写入票据和 CreateRoom 请求。</summary>
    public enum RoomSyncMode
    {
        /// <summary>状态同步（NetSync [SyncVar] / RPC）：推荐一 Scene 一局，Scene 线程独占。 值 0。</summary>
        StateSync = 0,

        /// <summary>帧同步（NetSync FrameSyncChannel）：推荐一 Scene 多局，逻辑轻、可复用线程。 值 1。</summary>
        FrameSync = 1,
    }

    /// <summary>Room Scene 对外（outer）使用的传输协议。与 Fantasy 配置里 outer.protocol 对应。</summary>
    public enum RoomProtocol
    {
        Tcp = 0,
        Kcp = 1,
        WebSocket = 2,
    }

    /// <summary>房间结束原因。会出现在 R2C_RoomClosed 与 R2G_RoomClosedRequest 里。</summary>
    public enum RoomEndReason
    {
        /// <summary>业务正常结束（打完一局 / 主动收尾）。</summary>
        Completed = 0,

        /// <summary>服务端主动关闭（排空 / 管理端操作 / 客户端全部掉线等业务决定）。</summary>
        ClosedByServer = 1,

        /// <summary>超时。由业务判定后调用 RoomRuntime.End 使用。</summary>
        Timeout = 2,

        /// <summary>房间内部异常（tick 抛异常等），框架兜底关闭。</summary>
        Fault = 3,
    }

    /// <summary>RoomKit 通用错误码（写入 Fantasy 响应的 ErrorCode 字段，0 表示成功）。</summary>
    public static class RoomErrorCode
    {
        public const uint Success = 0;

        /// <summary>没有空闲房间槽位（Game 侧分配失败）。</summary>
        public const uint NoCapacity = 20001;

        /// <summary>同一个 RoomId 已经存在。</summary>
        public const uint RoomAlreadyExists = 20002;

        /// <summary>房间满员。</summary>
        public const uint RoomFull = 20003;

        /// <summary>目标房间不存在（未开局或已结束）。</summary>
        public const uint RoomNotFound = 20004;

        /// <summary>票据格式错误或签名不对。</summary>
        public const uint InvalidTicket = 20010;

        /// <summary>票据已过期。</summary>
        public const uint TicketExpired = 20011;

        /// <summary>同一个玩家重复加入同一房间。</summary>
        public const uint DuplicateJoin = 20012;

        /// <summary>这条连接已经加入过房间，不能重复使用。</summary>
        public const uint AlreadyJoined = 20013;

        /// <summary>票据不是签发给本 Scene 的。</summary>
        public const uint SceneMismatch = 20014;

        /// <summary>请求参数不合法。</summary>
        public const uint InvalidRequest = 20015;

        /// <summary>房间宿主不可用（未初始化 / 开局回调抛异常）。</summary>
        public const uint RoomUnavailable = 20016;

        /// <summary>目标 Scene 不可达或调用失败。</summary>
        public const uint SceneUnreachable = 20017;
    }

    /// <summary>参数校验辅助。</summary>
    internal static class Guard
    {
        public static string NotEmpty(string? value, string name)
        {
            if (string.IsNullOrEmpty(value)) throw new ArgumentException(name + " 不能为空", name);
            return value!;
        }
    }
}
