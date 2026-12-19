using System;
using System.Collections.Generic;
using RoomKit;
using Xunit;

namespace RoomKit.Tests;

public class ChannelNetTransportTests
{
    private sealed class FakeChannel : IByteChannel
    {
        public readonly List<byte[]> Sent = new();
        public int CloseCount;

        public void Send(byte[] payload) => Sent.Add(payload);

        public void Close() => CloseCount++;
    }

    [Fact]
    public void ServerMode_EventsAreQueuedAndDispatchedInPoll()
    {
        var transport = new ChannelNetTransport();
        transport.StartServer(0);

        var connected = new List<int>();
        var disconnected = new List<int>();
        var data = new List<(int ConnId, byte[] Payload)>();
        transport.ClientConnected += id => connected.Add(id);
        transport.ClientDisconnected += id => disconnected.Add(id);
        transport.DataReceived += (id, payload) => data.Add((id, payload));

        var channel = new FakeChannel();
        var connId = transport.AttachClient(channel, "tag");
        Assert.Equal(1, connId);
        Assert.Empty(connected); // 未 Poll 不派发
        Assert.True(transport.TryGetTag(connId, out var tag));
        Assert.Equal("tag", tag);

        transport.Poll();
        Assert.Equal(new[] { connId }, connected);

        transport.Receive(connId, new byte[] { 1, 2, 3 });
        transport.Poll();
        Assert.Single(data);
        Assert.Equal(connId, data[0].ConnId);
        Assert.Equal(new byte[] { 1, 2, 3 }, data[0].Payload);

        transport.SendToClient(connId, new byte[] { 9, 9 });
        Assert.Single(channel.Sent);
        Assert.Equal(new byte[] { 9, 9 }, channel.Sent[0]);

        transport.NotifyClientDisconnected(connId);
        transport.NotifyClientDisconnected(connId); // 幂等
        transport.Poll();
        Assert.Equal(new[] { connId }, disconnected);
    }

    [Fact]
    public void Stop_RespectsCloseChannelsOnStop()
    {
        var transport = new ChannelNetTransport();
        transport.StartServer(0);
        var c1 = new FakeChannel();
        transport.AttachClient(c1);

        transport.CloseChannelsOnStop = false;
        transport.Stop();
        Assert.Equal(0, c1.CloseCount);

        var transport2 = new ChannelNetTransport();
        transport2.StartServer(0);
        var c2 = new FakeChannel();
        transport2.AttachClient(c2);
        transport2.Stop();
        Assert.Equal(1, c2.CloseCount);
    }

    [Fact]
    public void DisconnectClient_RemovesAndClosesAndQueuesDisconnected()
    {
        var transport = new ChannelNetTransport();
        transport.StartServer(0);
        var disconnected = new List<int>();
        transport.ClientDisconnected += id => disconnected.Add(id);

        var channel = new FakeChannel();
        var connId = transport.AttachClient(channel);
        transport.Poll();
        Assert.True(transport.IsClientAttached(connId));

        transport.DisconnectClient(connId);
        Assert.False(transport.IsClientAttached(connId));
        Assert.Equal(1, channel.CloseCount);

        transport.Poll();
        Assert.Equal(new[] { connId }, disconnected);
    }

    [Fact]
    public void ClientMode_AttachSendReceiveDisconnect()
    {
        var transport = new ChannelNetTransport();
        var connected = 0;
        var disconnected = 0;
        var received = new List<byte[]>();
        transport.ClientConnected += _ => connected++;
        transport.ClientDisconnected += _ => disconnected++;
        transport.DataReceived += (_, payload) => received.Add(payload);

        var channel = new FakeChannel();
        transport.AttachServerChannel(channel);
        transport.StartClient("host", 1234);

        transport.Poll();
        Assert.Equal(1, connected);
        Assert.True(transport.IsClientConnected);

        transport.SendToServer(new byte[] { 7 });
        Assert.Single(channel.Sent);
        Assert.Equal(new byte[] { 7 }, channel.Sent[0]);

        transport.ReceiveFromServer(new byte[] { 8, 9 });
        transport.Poll();
        Assert.Single(received);
        Assert.Equal(new byte[] { 8, 9 }, received[0]);

        transport.NotifyServerDisconnected();
        transport.NotifyServerDisconnected(); // 幂等
        transport.Poll();
        Assert.Equal(1, disconnected);
        Assert.False(transport.IsClientConnected);
    }
}
