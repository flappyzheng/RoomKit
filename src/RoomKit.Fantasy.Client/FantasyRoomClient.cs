using System;
using System.Threading.Tasks;
using Fantasy;
using Fantasy.Network;
using NetSync;

namespace RoomKit.Fantasy.Client
{
    /// <summary>进房失败：ErrorCode 为 RoomErrorCode（或房间返回的业务错误码）。</summary>
    public sealed class RoomJoinException : Exception
    {
        public uint ErrorCode { get; }

        public RoomJoinException(uint errorCode)
            : base("加入房间失败，错误码 " + errorCode)
        {
            ErrorCode = errorCode;
        }
    }

    /// <summary>把 Fantasy 客户端 Session 包成字节通道，供 ChannelNetTransport 使用。</summary>
    internal sealed class SessionClientChannel : IByteChannel
    {
        private readonly Session _session;

        public SessionClientChannel(Session session)
        {
            _session = session;
        }

        public void Send(byte[] payload)
        {
            if (payload == null || payload.Length == 0) return;
            if (_session.IsDisposed) return;
            var message = C2R_RoomFrame.Create();
            message.Payload = payload;
            _session.Send(message);
        }

        public void Close()
        {
            if (!_session.IsDisposed) _session.Dispose();
        }
    }

    /// <summary>
    /// 客户端直连 Room Scene 的房间客户端：
    /// 1. Session.Connect 到 Game 下发的 host:port；
    /// 2. 先订阅 R2C_RoomFrame / R2C_RoomClosed，再发 C2R_JoinRoomRequest 验票；
    /// 3. 验票通过后把 Session 字节通道接到 <see cref="ChannelNetTransport"/>，启动 NetWorld.StartClient。
    ///
    /// 之后每帧（Unity 的 Update / 控制台循环）调用 <see cref="Tick"/> 驱动 NetWorld。
    /// 注意：NetSync 客户端需要本地同样注册场景对象（world.RegisterSceneObject），与服务器 netId 一致。
    /// </summary>
    public sealed class FantasyRoomClient : IDisposable
    {
        private bool _disposed;

        public NetWorld World { get; } = new NetWorld();

        public ChannelNetTransport Transport { get; } = new ChannelNetTransport();

        public Session Session { get; private set; } = null!;

        /// <summary>房间推荐的 NetSync tick 间隔（毫秒），来自 R2C_JoinRoomResponse。</summary>
        public int TickMs { get; private set; } = 50;

        /// <summary>房间结束通知（R2C_RoomClosed），参数为 RoomEndReason 数值。</summary>
        public event Action<int>? RoomClosed;

        /// <summary>底层 Fantasy Session 断开。</summary>
        public event Action<SessionDisconnectReason>? Disconnected;

        private FantasyRoomClient()
        {
        }

        /// <summary>连接 Room Scene 并完成验票，返回已启动 NetSync 客户端的实例。</summary>
        public static async Task<FantasyRoomClient> ConnectAsync(
            string host,
            int port,
            RoomProtocol protocol,
            string ticket,
            int connectTimeoutMs = 5000)
        {
            if (string.IsNullOrEmpty(host)) throw new ArgumentException("host 不能为空", nameof(host));
            if (port <= 0 || port > 65535) throw new ArgumentOutOfRangeException(nameof(port));
            if (string.IsNullOrEmpty(ticket)) throw new ArgumentException("ticket 不能为空", nameof(ticket));

            var address = host + ":" + port;
            var session = await Session.Connect(address, ToNetworkProtocol(protocol), connectTimeoutMs, 2000, 8000);
            var client = new FantasyRoomClient { Session = session };

            // 先订阅推送，再发加入请求：避免服务端在 Join 响应前后立刻下发的帧丢失
            session.On<R2C_RoomFrame>((s, message) => client.Transport.ReceiveFromServer(message.Payload));
            session.On<R2C_RoomClosed>((s, message) => client.HandleRoomClosed(message.Reason));
            session.Disconnected += client.HandleSessionDisconnected;

            uint errorCode;
            int tickMs;
            try
            {
                var response = await session.C2R_JoinRoomRequest(ticket);
                errorCode = response.ErrorCode;
                tickMs = response.TickMs;
                response.Dispose();
            }
            catch (Exception)
            {
                session.Dispose();
                throw;
            }

            if (errorCode != 0)
            {
                session.Dispose();
                throw new RoomJoinException(errorCode);
            }

            client.TickMs = tickMs > 0 ? tickMs : 50;
            client.Transport.AttachServerChannel(new SessionClientChannel(session));
            client.World.StartClient(client.Transport, host, port);
            return client;
        }

        /// <summary>注册本地场景对象（netId 与服务器一致），必须在开始 Tick 前调用。</summary>
        public NetObject RegisterSceneObject(uint netId, params object[] behaviours)
        {
            return World.RegisterSceneObject(netId, behaviours);
        }

        /// <summary>推进 NetSync 客户端（收包派发 + 本地表现回调）。</summary>
        public void Tick(double deltaSeconds)
        {
            if (_disposed) return;
            if (World.Mode == NetWorldMode.None) return;
            World.Tick(deltaSeconds);
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;

            try
            {
                World.Stop();
            }
            catch (Exception)
            {
                // ignore
            }

            if (Session != null && !Session.IsDisposed)
            {
                try
                {
                    Session.Dispose();
                }
                catch (Exception)
                {
                    // ignore
                }
            }
        }

        private void HandleRoomClosed(int reason)
        {
            Transport.NotifyServerDisconnected();
            RoomClosed?.Invoke(reason);
        }

        private void HandleSessionDisconnected(Session session, SessionDisconnectReason reason)
        {
            Transport.NotifyServerDisconnected();
            Disconnected?.Invoke(reason);
        }

        private static NetworkProtocolType ToNetworkProtocol(RoomProtocol protocol)
        {
            switch (protocol)
            {
                case RoomProtocol.Tcp: return NetworkProtocolType.TCP;
                case RoomProtocol.Kcp: return NetworkProtocolType.KCP;
                case RoomProtocol.WebSocket: return NetworkProtocolType.WebSocket;
                default: throw new NotSupportedException("不支持的协议: " + protocol);
            }
        }
    }
}
