using System;
using System.Linq;
using RoomKit;
using Xunit;

namespace RoomKit.Tests;

public class RoomSceneHealthTests
{
    private static RoomSceneReport Report(uint sceneId, int capacity = 1, int activeRooms = 0, RoomSyncMode mode = RoomSyncMode.StateSync, string version = "v1")
    {
        return new RoomSceneReport
        {
            SceneId = sceneId,
            SceneType = "Room",
            SyncMode = mode,
            Capacity = capacity,
            ActiveRooms = activeRooms,
            Version = version,
        };
    }

    [Fact]
    public void Heartbeat_RegistersAndRenewsLease()
    {
        var table = new RoomSceneHealthTable();

        var lease = table.Heartbeat(Report(1, capacity: 1, activeRooms: 0), 1000, 10_000, out var isNew, out var recovered);

        Assert.True(isNew);
        Assert.False(recovered);
        Assert.Equal(1u, lease.SceneId);
        Assert.Equal(1000, lease.RegisteredAtMs);
        Assert.Equal(1000, lease.LastHeartbeatMs);
        Assert.Equal(11_000, lease.LeaseExpiresAtMs);
        Assert.False(lease.IsFaulted);

        var renewed = table.Heartbeat(Report(1, capacity: 2, activeRooms: 1, version: "v2"), 4000, 10_000, out isNew, out recovered);

        Assert.False(isNew);
        Assert.False(recovered);
        Assert.Same(lease, renewed);
        Assert.Equal(1000, renewed.RegisteredAtMs);
        Assert.Equal(4000, renewed.LastHeartbeatMs);
        Assert.Equal(14_000, renewed.LeaseExpiresAtMs);
        Assert.Equal(2, renewed.Capacity);
        Assert.Equal(1, renewed.ActiveRooms);
        Assert.Equal("v2", renewed.Version);
    }

    [Fact]
    public void SweepExpired_MarksFaultedOnce_AndHeartbeatRecovers()
    {
        var table = new RoomSceneHealthTable();
        table.Heartbeat(Report(10), 1000, 10_000, out _, out _);

        Assert.Equal(0, table.SweepExpired(10_999, out var none));
        Assert.Empty(none);

        Assert.Equal(1, table.SweepExpired(11_000, out var expired));
        var faulted = Assert.Single(expired);
        Assert.Equal(10u, faulted.SceneId);
        Assert.True(faulted.IsFaulted);

        // 已 Faulted 不重复上报
        Assert.Equal(0, table.SweepExpired(12_000, out _));

        // 心跳恢复并重新计算租约
        var recoveredLease = table.Heartbeat(Report(10, activeRooms: 0), 13_000, 10_000, out var isNew, out var recovered);
        Assert.False(isNew);
        Assert.True(recovered);
        Assert.False(recoveredLease.IsFaulted);
        Assert.Equal(23_000, recoveredLease.LeaseExpiresAtMs);
        Assert.Equal(0, table.SweepExpired(22_999, out _));
    }

    [Fact]
    public void LeasesAreIsolatedByScene()
    {
        var table = new RoomSceneHealthTable();
        table.Heartbeat(Report(1, capacity: 1), 1000, 5000, out _, out _);
        table.Heartbeat(Report(2, capacity: 4, mode: RoomSyncMode.FrameSync), 1000, 10_000, out _, out _);

        Assert.Equal(2, table.Count);
        Assert.Equal(1, table.SweepExpired(6000, out var expired));
        Assert.Equal(1u, expired.Single().SceneId);
        Assert.True(table.TryGet(2, out var scene2));
        Assert.False(scene2!.IsFaulted);
        Assert.Equal(4, scene2.Capacity);
        Assert.Equal(RoomSyncMode.FrameSync, scene2.SyncMode);

        Assert.True(table.Remove(1));
        Assert.False(table.TryGet(1, out _));
    }

    [Fact]
    public void InvalidReport_Throws()
    {
        var table = new RoomSceneHealthTable();

        Assert.Throws<ArgumentOutOfRangeException>(() =>
            table.Heartbeat(new RoomSceneReport { SceneId = 0, SceneType = "Room", Capacity = 1 }, 0, 1000, out _, out _));
        Assert.Throws<ArgumentException>(() =>
            table.Heartbeat(new RoomSceneReport { SceneId = 1, SceneType = "", Capacity = 1 }, 0, 1000, out _, out _));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            table.Heartbeat(Report(1, capacity: -1), 0, 1000, out _, out _));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            table.Heartbeat(Report(1), 0, 0, out _, out _));
    }

    [Fact]
    public void CapacityZero_MeansDraining_AndRecoversWhenCapacityReturns()
    {
        var table = new RoomSceneHealthTable();
        var lease = table.Heartbeat(Report(1, capacity: 1), 1000, 10_000, out _, out _);
        Assert.False(lease.Draining);

        var draining = table.Heartbeat(Report(1, capacity: 0, activeRooms: 1), 2000, 10_000, out _, out _);
        Assert.True(draining.Draining);
        Assert.Equal(0, draining.Capacity);
        Assert.Equal(12_000, draining.LeaseExpiresAtMs);

        var resumed = table.Heartbeat(Report(1, capacity: 1), 3000, 10_000, out _, out _);
        Assert.False(resumed.Draining);
        Assert.Equal(1, resumed.Capacity);
    }
}
