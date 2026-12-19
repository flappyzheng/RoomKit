using Fantasy;
using Fantasy.Network;

namespace RoomKit.Fantasy
{
    /// <summary>
    /// Fantasy Session 上的字节通道：把 NetSync 帧包进 R2C_RoomFrame / 从 C2R_RoomFrame 取出。
    /// 只能在所属 Room Scene 线程上调用（NetSync Tick 与 Fantasy 消息处理器都在该线程）。
    /// </summary>
    internal sealed class FantasyRoomSessionChannel : IByteChannel
    {
        private readonly Session _session;

        public FantasyRoomSessionChannel(Session session)
        {
            _session = session;
        }

        public Session Session => _session;

        public void Send(byte[] payload)
        {
            if (payload == null || payload.Length == 0) return;
            if (_session.IsDisposed) return;

            var message = R2C_RoomFrame.Create();
            message.Payload = payload;
            _session.Send(message);
        }

        public void Close()
        {
            if (!_session.IsDisposed)
            {
                _session.Dispose();
            }
        }
    }
}
