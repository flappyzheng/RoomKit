using System;
using RoomKit;
using Xunit;

namespace RoomKit.Tests;

public class RoomTicketTests
{
    [Fact]
    public void IssueAndValidate_RoundTrips()
    {
        long now = 1_700_000_000_000;
        var codec = new RoomTicketCodec("secret-a", () => now);

        var token = codec.Issue(new RoomTicketClaims
        {
            RoomId = "room-1",
            PlayerId = 42,
            Seat = 1,
            SceneType = "Room",
            SceneId = 1001,
            SyncMode = RoomSyncMode.FrameSync,
        }, ttlMs: 60_000);

        Assert.True(codec.TryValidate(token, out var claims, out var error));
        Assert.Equal(RoomTicketError.None, error);
        Assert.Equal("room-1", claims.RoomId);
        Assert.Equal(42, claims.PlayerId);
        Assert.Equal(1, claims.Seat);
        Assert.Equal("Room", claims.SceneType);
        Assert.Equal(1001u, claims.SceneId);
        Assert.Equal(RoomSyncMode.FrameSync, claims.SyncMode);
        Assert.Equal(now + 60_000, claims.ExpireAtUnixMs);
    }

    [Fact]
    public void TamperedPayload_FailsWithBadSignature()
    {
        var codec = new RoomTicketCodec("secret-a", () => 1_700_000_000_000);
        var tokenA = codec.Issue(new RoomTicketClaims { RoomId = "room-1", PlayerId = 1, SceneType = "Room", SceneId = 1 });
        var tokenB = codec.Issue(new RoomTicketClaims { RoomId = "room-2", PlayerId = 2, SceneType = "Room", SceneId = 1 }, ttlMs: 10_000);

        // 用另一张合法票据的 payload 拼上原签名：格式合法但签名对不上
        var partsA = tokenA.Split('.');
        var partsB = tokenB.Split('.');
        var tampered = partsA[0] + "." + partsB[1] + "." + partsA[2];

        Assert.False(codec.TryValidate(tampered, out _, out var error));
        Assert.Equal(RoomTicketError.BadSignature, error);
    }

    [Fact]
    public void WrongSecret_FailsWithBadSignature()
    {
        var issuer = new RoomTicketCodec("secret-a", () => 1_700_000_000_000);
        var checker = new RoomTicketCodec("secret-b", () => 1_700_000_000_000);
        var token = issuer.Issue(new RoomTicketClaims { RoomId = "room-1", PlayerId = 1, SceneType = "Room", SceneId = 1 });

        Assert.False(checker.TryValidate(token, out _, out var error));
        Assert.Equal(RoomTicketError.BadSignature, error);
    }

    [Fact]
    public void Expired_FailsWithExpired()
    {
        long now = 1_700_000_000_000;
        var codec = new RoomTicketCodec("secret-a", () => now);
        var token = codec.Issue(new RoomTicketClaims { RoomId = "room-1", PlayerId = 1, SceneType = "Room", SceneId = 1 }, ttlMs: 1_000);

        now += 1_000; // 恰好到期
        Assert.False(codec.TryValidate(token, out _, out var error));
        Assert.Equal(RoomTicketError.Expired, error);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not-a-ticket")]
    [InlineData("rk1.onlytwo")]
    [InlineData("rk1.a.b.c")]
    [InlineData("rk2.abc.def")]
    public void MalformedOrWrongPrefix_IsRejected(string? token)
    {
        var codec = new RoomTicketCodec("secret-a", () => 1_700_000_000_000);
        Assert.False(codec.TryValidate(token, out _, out var error));
        Assert.True(error == RoomTicketError.Malformed || error == RoomTicketError.UnsupportedVersion);
    }

    [Fact]
    public void EmptySecret_Throws()
    {
        Assert.Throws<ArgumentException>(() => new RoomTicketCodec(""));
    }
}
