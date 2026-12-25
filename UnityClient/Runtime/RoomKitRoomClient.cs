#nullable enable
using System;
using System.Threading.Tasks;
using Fantasy;
using Fantasy.Network;
using NetSync;

namespace RoomKit.Unity
{
    /// <summary>进房结果：ErrorCode 为 RoomErrorCode（或房间返回的业务错误码），TickMs 为房间推荐帧间隔。</summary>
    public struct RoomJoinResult
    {
        public uint ErrorCode;
        public int TickMs;
    }

    /// <summary>
    /// 协议胶水接口：RoomKit 客户端不直接引用游戏生成的协议类型，
    /// 由消费方用 Fantasy ProtocolExport 生成的 Room 协议（Join / Frame / Closed）实现本接口。
    /// </summary>
    public interface IRoomProtocolAdapter
    {
        /// <summary>订阅 Room Scene 下推：R2C_RoomFrame（字节帧）与 R2C_RoomClosed（结束原因）。</summary>
        void SubscribeFrames(Session session, Action<byte[]> onFrame, Action<int> onRoomClosed);

        /// <summary>发送 C2R_JoinRoomRequest 验票（返回 ErrorCode / TickMs）。</summary>
        Task<RoomJoinResult> JoinAsync(Session session, string ticket);

        /// <summary>发送 C2R_RoomFrame（NetSync 帧字节）。</summary>
        void SendRoomFrame(Session session, byte[] payload);
    }

    /// <summary>
    /// 专用战斗服 RoomKit 客户端连接管理（Unity / Fantasy-Next.Unity）：
    /// 连 Room Scene outer → 验票进房 → 把帧桥接到 <see cref="FantasyRoomNetTransport"/>，
    /// 再由业务把它注入 NetSync.NetworkManager.ExternalTransport 启动 NetWorld。
    /// 支持断线重连（同一票据重新验票，Room Scene 按 PlayerId 识别重连）与战斗结束清理。
    /// </summary>
    public sealed class RoomKitRoomClient
    {
        private readonly IRoomProtocolAdapter _adapter;
        private readonly Func<string, int, string>? _endpointResolver;

        private Session? _session;
        private FantasyRoomNetTransport? _transport;
        private string _host = string.Empty;
        private int _port;
        private string _ticket = string.Empty;
        private bool _closedByServer;
        private bool _closedByClient;
        private bool _connecting;

        public Action<string> LogInfo = NetLog.Info;
        public Action<string> LogWarning = NetLog.Warning;
        public Action<string> LogError = NetLog.Error;

        /// <param name="adapter">游戏协议胶水（生成的 Room 协议）。</param>
        /// <param name="endpointResolver">
        /// 可选：把 host:port 解析为最终连接地址（例如 WebGL 下映射为 wss://域名/路径）；
        /// 为空时按 ws:// 前缀原样使用，否则拼 host:port。
        /// </param>
        public RoomKitRoomClient(IRoomProtocolAdapter adapter, Func<string, int, string>? endpointResolver = null)
        {
            _adapter = adapter ?? throw new ArgumentNullException(nameof(adapter));
            _endpointResolver = endpointResolver;
        }

        public bool IsConnecting => _connecting;

        public int ServerTickMs { get; private set; } = 50;

        public bool ClosedByServer => _closedByServer;

        public async Task<FantasyRoomNetTransport?> ConnectAsync(string host, int port, string ticket)
        {
            _host = host ?? string.Empty;
            _port = port;
            _ticket = ticket ?? string.Empty;
            _closedByServer = false;
            _closedByClient = false;
            ServerTickMs = 50;
            return await ConnectInternalAsync(null);
        }

        private async Task<FantasyRoomNetTransport?> ConnectInternalAsync(FantasyRoomNetTransport? previous)
        {
            if (_connecting) return null;
            _connecting = true;
            Session? session = null;
            try
            {
                if (Client.Context == null)
                {
                    Client.Start();
                }

                await Client.Initialized;
                if (_closedByClient) return null;

                var endpoint = BuildEndpoint(_host, _port);
                session = await Session.Connect(endpoint, NetworkProtocolType.WebSocket, 5000, 2000, 8000);
                var transport = new FantasyRoomNetTransport();
                transport.AttachSender(payload => _adapter.SendRoomFrame(session, payload));

                _adapter.SubscribeFrames(
                    session,
                    payload => transport.ReceiveFromServer(payload),
                    reason =>
                    {
                        _closedByServer = true;
                        LogInfo($"[RoomKit] 房间结束 reason={reason}");
                        transport.NotifyServerDisconnected();
                    });

                session.Disconnected += (_, reason) =>
                {
                    if (!_closedByServer)
                    {
                        LogWarning($"[RoomKit] Room Scene 连接断开 reason={reason}");
                    }

                    transport.NotifyServerDisconnected();
                };

                // 先入队 Connected，保证服务端在 Join 响应后立刻推送的帧不会排到 Connected 前面
                transport.MarkConnected();
                var join = await _adapter.JoinAsync(session, _ticket);
                if (join.ErrorCode != 0)
                {
                    LogError($"[RoomKit] 验票进房失败 code={join.ErrorCode} {_host}:{_port}");
                    session.Dispose();
                    return null;
                }

                ServerTickMs = join.TickMs > 0 ? join.TickMs : 50;
                if (previous != null)
                {
                    previous.Stop();
                }

                _session = session;
                _transport = transport;
                LogInfo($"[RoomKit] Room Scene 进房成功 {_host}:{_port} tickMs={ServerTickMs}");
                return transport;
            }
            catch (Exception e)
            {
                LogError($"[RoomKit] Room Scene 连接失败 {_host}:{_port}：{e}");
                if (session != null && !session.IsDisposed)
                {
                    try { session.Dispose(); } catch { }
                }

                return null;
            }
            finally
            {
                _connecting = false;
            }
        }

        public async Task<FantasyRoomNetTransport?> ReconnectAsync()
        {
            if (_closedByClient || _closedByServer || string.IsNullOrEmpty(_ticket))
            {
                return null;
            }

            if (_connecting) return null;

            var old = _session;
            if (old != null && !old.IsDisposed)
            {
                try { old.Dispose(); } catch { }
            }

            return await ConnectInternalAsync(_transport);
        }

        public void Close()
        {
            _closedByClient = true;
            _connecting = false;
            if (_session != null)
            {
                try
                {
                    if (!_session.IsDisposed) _session.Dispose();
                }
                catch (Exception)
                {
                    // ignore
                }
            }

            _transport?.Stop();
            _session = null;
            _transport = null;
            _ticket = string.Empty;
        }

        private string BuildEndpoint(string host, int port)
        {
            if (_endpointResolver != null)
            {
                var resolved = _endpointResolver(host, port);
                if (!string.IsNullOrEmpty(resolved)) return resolved;
            }

            if (string.IsNullOrEmpty(host)) return "127.0.0.1:" + port;
            if (host.StartsWith("ws://", StringComparison.OrdinalIgnoreCase) ||
                host.StartsWith("wss://", StringComparison.OrdinalIgnoreCase))
            {
                return host.TrimEnd('/');
            }

            return host + ":" + port;
        }
    }
}
