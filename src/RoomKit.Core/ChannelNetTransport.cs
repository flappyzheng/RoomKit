#nullable enable
using System;
using System.Collections.Generic;
using NetSync;

namespace RoomKit
{
    /// <summary>
    /// 一条可靠有序的字节通道。Fantasy Session、测试内存通道等都实现它。
    /// 由框架适配层驱动：收到数据调通道使用者的 OnData 回调，而不是通道自己持有事件。
    /// </summary>
    public interface IByteChannel
    {
        /// <summary>发送一帧字节。必须在所属 Scene / 主线程调用。</summary>
        void Send(byte[] payload);

        /// <summary>关闭这条通道（断开连接）。可重复调用。</summary>
        void Close();
    }

    /// <summary>
    /// 把 <see cref="IByteChannel"/> 桥接成 NetSync 的 <see cref="INetTransport"/>。
    /// 这是框架无关的适配层：不依赖 Fantasy / Unity，只依赖 NetSync.Core。
    ///
    /// 服务端（StartServer）：
    ///   - 框架在玩家验票通过后调用 <see cref="AttachClient"/> 拿到 connId；
    ///   - 收到客户端帧调用 <see cref="Receive"/>；
    ///   - 客户端断开调用 <see cref="NotifyClientDisconnected"/>。
    /// 客户端（StartClient）：
    ///   - 适配器先建好通道并调用 <see cref="AttachServerChannel"/>，再 world.StartClient(transport, host, port)；
    ///   - 收到服务端帧调用 <see cref="ReceiveFromServer"/>；
    ///   - 会话断开调用 <see cref="NotifyServerDisconnected"/>。
    ///
    /// 所有事件（ClientConnected / ClientDisconnected / DataReceived）都先入队，
    /// 在 NetWorld.Tick → <see cref="Poll"/> 里按入队顺序派发，保证在所属线程执行。
    /// </summary>
    public sealed class ChannelNetTransport : INetTransport
    {
        private enum EventKind
        {
            Connected = 1,
            Disconnected = 2,
            Data = 3,
        }

        private struct PendingEvent
        {
            public EventKind Kind;
            public int ConnId;
            public byte[]? Payload;
        }

        private sealed class ServerClient
        {
            public IByteChannel Channel = null!;
            public object? Tag;
        }

        private readonly Dictionary<int, ServerClient> _clients = new Dictionary<int, ServerClient>();
        private readonly Queue<PendingEvent> _events = new Queue<PendingEvent>();
        private int _nextConnId = 1;
        private bool _serverActive;
        private bool _clientActive;
        private bool _clientConnected;
        private IByteChannel? _clientChannel;

        public event Action<int>? ClientConnected;

        public event Action<int>? ClientDisconnected;

        public event Action<int, byte[]>? DataReceived;

        public bool IsServerActive => _serverActive;

        public bool IsClientActive => _clientActive;

        public bool IsClientConnected => _clientConnected;

        /// <summary>
        /// Stop() 时是否关闭附着在服务端上的通道。默认 true；
        /// Fantasy 房间宿主会在发完 R2C_RoomClosed 后自己延迟关闭 Session，因此置 false。
        /// </summary>
        public bool CloseChannelsOnStop { get; set; } = true;

        /// <summary>服务端当前已附着的连接数（含已入队等待派发 Disconnected 的）。</summary>
        public int ConnectedClientCount => _clients.Count;

        // ---------------- 服务端驱动接口 ----------------

        /// <summary>附着一条客户端通道并分配 connId（从 1 开始递增）。</summary>
        public int AttachClient(IByteChannel channel, object? tag = null)
        {
            if (channel == null) throw new ArgumentNullException(nameof(channel));
            var connId = _nextConnId++;
            _clients[connId] = new ServerClient { Channel = channel, Tag = tag };
            _events.Enqueue(new PendingEvent { Kind = EventKind.Connected, ConnId = connId });
            return connId;
        }

        public bool TryGetTag(int connId, out object? tag)
        {
            if (_clients.TryGetValue(connId, out var client))
            {
                tag = client.Tag;
                return true;
            }

            tag = null;
            return false;
        }

        public bool IsClientAttached(int connId)
        {
            return _clients.ContainsKey(connId);
        }

        /// <summary>服务端收到某连接的字节帧（会拷贝一次，调用方可以复用/归还入参缓冲）。</summary>
        public void Receive(int connId, byte[]? payload)
        {
            if (payload == null || payload.Length == 0) return;
            if (!_clients.ContainsKey(connId)) return;
            _events.Enqueue(new PendingEvent { Kind = EventKind.Data, ConnId = connId, Payload = Copy(payload) });
        }

        /// <summary>通知某连接已断开（幂等）。</summary>
        public void NotifyClientDisconnected(int connId)
        {
            if (!_clients.Remove(connId)) return;
            _events.Enqueue(new PendingEvent { Kind = EventKind.Disconnected, ConnId = connId });
        }

        // ---------------- 客户端驱动接口 ----------------

        /// <summary>绑定已经连接并完成握手（验票）的通道，然后调用 world.StartClient。</summary>
        public void AttachServerChannel(IByteChannel channel)
        {
            if (channel == null) throw new ArgumentNullException(nameof(channel));
            if (_clientChannel != null) throw new InvalidOperationException("已经绑定过通道");
            _clientChannel = channel;
            _clientActive = true;
            _clientConnected = true;
            _events.Enqueue(new PendingEvent { Kind = EventKind.Connected, ConnId = 0 });
        }

        /// <summary>客户端收到服务端字节帧。</summary>
        public void ReceiveFromServer(byte[]? payload)
        {
            if (payload == null || payload.Length == 0) return;
            if (_clientChannel == null) return;
            _events.Enqueue(new PendingEvent { Kind = EventKind.Data, ConnId = 0, Payload = Copy(payload) });
        }

        /// <summary>客户端会话断开（幂等）。</summary>
        public void NotifyServerDisconnected()
        {
            if (!_clientConnected) return;
            _clientConnected = false;
            _clientActive = false;
            _events.Enqueue(new PendingEvent { Kind = EventKind.Disconnected, ConnId = 0 });
        }

        // ---------------- INetTransport ----------------

        public void StartServer(int port)
        {
            _serverActive = true;
        }

        public void StartClient(string host, int port)
        {
            // 通道由适配器提前通过 AttachServerChannel 绑定，这里不再建立连接。
            _clientActive = true;
        }

        public void Stop()
        {
            _serverActive = false;
            _clientActive = false;
            _clientConnected = false;
            _events.Clear();

            if (_clients.Count > 0)
            {
                var clients = new List<ServerClient>(_clients.Values);
                _clients.Clear();
                if (CloseChannelsOnStop)
                {
                    for (var i = 0; i < clients.Count; i++) SafeClose(clients[i].Channel);
                }
            }

            var clientChannel = _clientChannel;
            _clientChannel = null;
            if (clientChannel != null && CloseChannelsOnStop) SafeClose(clientChannel);
        }

        public void SendToClient(int connectionId, byte[] payload)
        {
            if (payload == null) return;
            if (!_clients.TryGetValue(connectionId, out var client)) return;
            try
            {
                client.Channel.Send(payload);
            }
            catch (Exception e)
            {
                NetLog.Warning("ChannelNetTransport.SendToClient 失败 conn=" + connectionId + ": " + e.Message);
            }
        }

        public void SendToServer(byte[] payload)
        {
            if (payload == null) return;
            var channel = _clientChannel;
            if (channel == null) return;
            try
            {
                channel.Send(payload);
            }
            catch (Exception e)
            {
                NetLog.Warning("ChannelNetTransport.SendToServer 失败: " + e.Message);
            }
        }

        /// <summary>派发进入本次调用前已经入队的事件。</summary>
        public void Poll()
        {
            var count = _events.Count;
            for (var i = 0; i < count; i++)
            {
                if (_events.Count == 0) break;
                var ev = _events.Dequeue();
                switch (ev.Kind)
                {
                    case EventKind.Connected:
                        ClientConnected?.Invoke(ev.ConnId);
                        break;
                    case EventKind.Disconnected:
                        ClientDisconnected?.Invoke(ev.ConnId);
                        break;
                    case EventKind.Data:
                        if (ev.Payload != null) DataReceived?.Invoke(ev.ConnId, ev.Payload);
                        break;
                }
            }
        }

        /// <summary>
        /// 服务端主动断开某条连接：立即从连接表摘掉并关闭通道，断开事件入队等下一次 Poll 派发。
        /// </summary>
        public void DisconnectClient(int connectionId)
        {
            if (!_clients.TryGetValue(connectionId, out var client)) return;
            _clients.Remove(connectionId);
            _events.Enqueue(new PendingEvent { Kind = EventKind.Disconnected, ConnId = connectionId });
            SafeClose(client.Channel);
        }

        private static byte[] Copy(byte[] source)
        {
            var copy = new byte[source.Length];
            Buffer.BlockCopy(source, 0, copy, 0, source.Length);
            return copy;
        }

        private static void SafeClose(IByteChannel channel)
        {
            try
            {
                channel.Close();
            }
            catch (Exception e)
            {
                NetLog.Warning("ChannelNetTransport 关闭通道失败: " + e.Message);
            }
        }
    }
}
