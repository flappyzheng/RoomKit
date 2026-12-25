#nullable enable
using System;
using System.Collections.Generic;
using NetSync;

namespace RoomKit.Unity
{
    /// <summary>
    /// RoomKit 形态 B 的 NetSync 客户端传输层：把 Room Scene 收到的字节帧桥接成 NetSync 的 INetTransport。
    /// 协议无关：发送端由调用方通过 <see cref="AttachSender"/> 注入（通常是把字节包成 C2R_RoomFrame）。
    /// 所有事件入队后由 NetWorld.Tick → Poll 在主线程按顺序派发。
    /// </summary>
    public sealed class FantasyRoomNetTransport : INetTransport
    {
        private enum EventKind { Connected = 1, Disconnected = 2, Data = 3 }

        private struct PendingEvent
        {
            public EventKind Kind;
            public byte[]? Payload;
        }

        private readonly Queue<PendingEvent> _events = new Queue<PendingEvent>();
        private Action<byte[]>? _sendFrame;
        private bool _connectedQueued;
        private bool _serverActive;
        private bool _clientActive;
        private bool _clientConnected;

        public event Action<int>? ClientConnected;
        public event Action<int>? ClientDisconnected;
        public event Action<int, byte[]>? DataReceived;

        public bool IsServerActive => _serverActive;
        public bool IsClientActive => _clientActive;
        public bool IsClientConnected => _clientConnected;

        /// <summary>注入发送端：把 NetSync 帧写到 Room Scene（例如 Fantasy Session 的 C2R_RoomFrame）。</summary>
        public void AttachSender(Action<byte[]> sendFrame)
        {
            _sendFrame = sendFrame;
        }

        /// <summary>验票通过后标记连接就绪：把 Connected 事件排在后续数据帧之前。</summary>
        public void MarkConnected()
        {
            if (_clientConnected) return;
            _clientConnected = true;
            _clientActive = true;
            if (!_connectedQueued)
            {
                _connectedQueued = true;
                _events.Enqueue(new PendingEvent { Kind = EventKind.Connected });
            }
        }

        public void ReceiveFromServer(byte[]? payload)
        {
            if (payload == null || payload.Length == 0) return;
            var copy = new byte[payload.Length];
            Buffer.BlockCopy(payload, 0, copy, 0, payload.Length);
            _events.Enqueue(new PendingEvent { Kind = EventKind.Data, Payload = copy });
        }

        public void NotifyServerDisconnected()
        {
            if (!_clientConnected && !_clientActive) return;
            _clientConnected = false;
            _clientActive = false;
            _events.Enqueue(new PendingEvent { Kind = EventKind.Disconnected });
        }

        public void StartServer(int port)
        {
            _serverActive = true;
        }

        public void StartClient(string host, int port)
        {
            _clientActive = true;
            if (!_clientConnected)
            {
                MarkConnected();
            }
        }

        public void Stop()
        {
            _serverActive = false;
            _clientActive = false;
            _clientConnected = false;
            _connectedQueued = false;
            _events.Clear();
            _sendFrame = null;
        }

        public void SendToClient(int connectionId, byte[] payload)
        {
        }

        public void SendToServer(byte[] payload)
        {
            if (payload == null || payload.Length == 0) return;
            var send = _sendFrame;
            if (send == null) return;
            try
            {
                send(payload);
            }
            catch (Exception e)
            {
                NetLog.Warning("[RoomKit] 发送战斗帧失败：" + e.Message);
            }
        }

        public void Poll()
        {
            while (_events.Count > 0)
            {
                var ev = _events.Dequeue();
                switch (ev.Kind)
                {
                    case EventKind.Connected:
                        ClientConnected?.Invoke(0);
                        break;
                    case EventKind.Disconnected:
                        ClientDisconnected?.Invoke(0);
                        break;
                    case EventKind.Data:
                        if (ev.Payload != null) DataReceived?.Invoke(0, ev.Payload);
                        break;
                }
            }
        }
    }
}
