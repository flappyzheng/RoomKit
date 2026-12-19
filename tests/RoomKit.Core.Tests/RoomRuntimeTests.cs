using System;
using System.Collections.Generic;
using NetSync;
using RoomKit;
using Xunit;

namespace RoomKit.Tests;

public class RoomRuntimeTests
{
    public sealed class TestBehaviour
    {
        [SyncVar] public int Hp = 100;

        public int ServerHitCalls;
        public string LastNotice = string.Empty;

        [Command]
        public void CmdHit(int amount)
        {
            ServerHitCalls++;
            Hp -= amount;
        }

        [ClientRpc]
        public void RpcNotice(string text)
        {
            LastNotice = text;
        }
    }

    private sealed class TestGame : IRoomGame
    {
        public int Started;
        public int Ended;
        public TestBehaviour? ServerBehaviour;
        public RoomEndInfo? EndInfo;

        public void OnRoomStarted(RoomRuntime room, RoomStartInfo info)
        {
            Started++;
            ServerBehaviour = new TestBehaviour();
            room.World.RegisterSceneObject(1, new object[] { ServerBehaviour });
        }

        public void OnRoomEnded(RoomRuntime room, RoomEndInfo info)
        {
            Ended++;
            EndInfo = info;
        }
    }

    private sealed class TestFactory : IRoomGameFactory
    {
        public TestGame? Last;

        public IRoomGame Create(RoomStartInfo info)
        {
            Last = new TestGame();
            return Last;
        }
    }

    private sealed class DelegateChannel : IByteChannel
    {
        private readonly Action<byte[]> _onSend;

        public DelegateChannel(Action<byte[]> onSend) => _onSend = onSend;

        public void Send(byte[] payload) => _onSend(payload);

        public void Close() { }
    }

    /// <summary>用两条 ChannelNetTransport 直连模拟“Room Scene ↔ 客户端”的完整链路。</summary>
    private sealed class RoomPipe
    {
        public readonly ChannelNetTransport ClientTransport = new();
        public readonly NetWorld ClientWorld = new();
        public readonly TestBehaviour ClientBehaviour = new();
        private readonly ChannelNetTransport _serverTransport;
        private int _connId;

        public RoomPipe(RoomRuntime room)
        {
            _serverTransport = room.Transport;
            _connId = room.AttachClient(new DelegateChannel(payload => ClientTransport.ReceiveFromServer(payload)));
            ClientTransport.AttachServerChannel(new DelegateChannel(payload =>
            {
                if (_connId > 0) _serverTransport.Receive(_connId, payload);
            }));
            ClientWorld.StartClient(ClientTransport, "test", 0);
            ClientWorld.RegisterSceneObject(1, new object[] { ClientBehaviour });
        }

        public void Tick(RoomRuntime room, int ticks = 2, double dt = 0.05)
        {
            for (var i = 0; i < ticks; i++)
            {
                room.Tick(dt);
                ClientWorld.Tick(dt);
            }
        }
    }

    private static RoomStartInfo NewInfo(string roomId, int maxPlayers = 2)
    {
        return new RoomStartInfo
        {
            RoomId = roomId,
            SyncMode = RoomSyncMode.StateSync,
            TickMs = 50,
            Seed = 123,
            MaxPlayers = maxPlayers,
            PlayerIds = new long[] { 1, 2 },
            SceneType = "Room",
            SceneId = 10,
        };
    }

    [Fact]
    public void EndToEnd_SyncVarCommandClientRpc_OverChannelTransport()
    {
        var factory = new TestFactory();
        var room = new RoomRuntime(NewInfo("r1"));
        room.Start(factory);
        var game = factory.Last!;
        Assert.True(room.IsRunning);

        var pipe = new RoomPipe(room);
        pipe.Tick(room);

        // 连接建立 + 首包下达后客户端就绪
        Assert.True(pipe.ClientWorld.IsClientReady);

        // 服务端改 SyncVar → 客户端收到
        game.ServerBehaviour!.Hp = 80;
        pipe.Tick(room);
        Assert.Equal(80, pipe.ClientBehaviour.Hp);

        // 客户端 Command → 服务器执行 → SyncVar 回传
        pipe.ClientWorld.SendCommand(pipe.ClientBehaviour, nameof(TestBehaviour.CmdHit), 10);
        pipe.Tick(room, 3);
        Assert.Equal(1, game.ServerBehaviour.ServerHitCalls);
        Assert.Equal(70, game.ServerBehaviour.Hp);
        Assert.Equal(70, pipe.ClientBehaviour.Hp);

        // 服务端 ClientRpc → 客户端执行
        room.World.SendClientRpc(game.ServerBehaviour, nameof(TestBehaviour.RpcNotice), "hello");
        pipe.Tick(room, 2);
        Assert.Equal("hello", pipe.ClientBehaviour.LastNotice);
    }

    [Fact]
    public void TwoRoomsInSameProcess_DoNotInterfere()
    {
        // 验证「一进程多 NetWorld 实例」：帧同步一 Scene 多局 / 同进程多房间的基础
        var factoryA = new TestFactory();
        var factoryB = new TestFactory();
        var roomA = new RoomRuntime(NewInfo("room-a"));
        var roomB = new RoomRuntime(NewInfo("room-b"));
        roomA.Start(factoryA);
        roomB.Start(factoryB);

        var pipeA = new RoomPipe(roomA);
        var pipeB = new RoomPipe(roomB);
        pipeA.Tick(roomA);
        pipeB.Tick(roomB);

        factoryA.Last!.ServerBehaviour!.Hp = 11;
        factoryB.Last!.ServerBehaviour!.Hp = 22;
        pipeA.Tick(roomA);
        pipeB.Tick(roomB);

        Assert.Equal(11, pipeA.ClientBehaviour.Hp);
        Assert.Equal(22, pipeB.ClientBehaviour.Hp);

        roomA.World.SendClientRpc(factoryA.Last.ServerBehaviour, nameof(TestBehaviour.RpcNotice), "A");
        pipeA.Tick(roomA, 2);
        pipeB.Tick(roomB, 2);
        Assert.Equal("A", pipeA.ClientBehaviour.LastNotice);
        Assert.Equal(string.Empty, pipeB.ClientBehaviour.LastNotice);
    }

    [Fact]
    public void End_FiresHooksAndStopsWorld_Idempotent()
    {
        var factory = new TestFactory();
        var room = new RoomRuntime(NewInfo("r1"));
        room.Start(factory);

        var endedCount = 0;
        RoomEndInfo? endedInfo = null;
        room.Ended += (_, info) =>
        {
            endedCount++;
            endedInfo = info;
        };

        room.End(RoomEndReason.Completed, new byte[] { 1, 2 });
        room.End(RoomEndReason.Fault); // 幂等

        Assert.True(room.IsEnded);
        Assert.False(room.IsRunning);
        Assert.Equal(1, factory.Last!.Ended);
        Assert.Equal(1, endedCount);
        Assert.Equal(RoomEndReason.Completed, endedInfo!.Reason);
        Assert.Equal(new byte[] { 1, 2 }, endedInfo.ResultPayload);
        Assert.Equal(RoomEndReason.Completed, factory.Last.EndInfo!.Reason);

        // 已结束后再 Tick 不报错也不生效
        room.Tick(0.05);
    }

    [Fact]
    public void Start_WithThrowingGame_RollsBackState()
    {
        var room = new RoomRuntime(NewInfo("r1"));
        Assert.Throws<InvalidOperationException>(() => room.Start(new ThrowingFactory()));
        Assert.False(room.IsRunning);
        Assert.False(room.IsEnded);
    }

    private sealed class ThrowingFactory : IRoomGameFactory
    {
        public IRoomGame Create(RoomStartInfo info) => throw new InvalidOperationException("boom");
    }
}
