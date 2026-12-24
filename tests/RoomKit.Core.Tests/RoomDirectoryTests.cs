using System;
using RoomKit;
using Xunit;

namespace RoomKit.Tests;

public class RoomDirectoryTests
{
    private static RoomSlot Slot(string id, uint sceneId, RoomSyncMode mode = RoomSyncMode.StateSync)
    {
        return new RoomSlot
        {
            SlotId = id,
            SceneType = "Room",
            SceneId = sceneId,
            Host = "127.0.0.1",
            Port = 20000 + (int)sceneId,
            Protocol = RoomProtocol.WebSocket,
            SyncMode = mode,
        };
    }

    [Fact]
    public void TryAcquire_FilterSelectsMatchingVersionSlot()
    {
        var dir = new RoomDirectory();
        var oldSlot = Slot("1", 1);
        oldSlot.Version = "v1";
        var newSlot = Slot("2", 2);
        newSlot.Version = "v2";
        dir.AddSlot(oldSlot);
        dir.AddSlot(newSlot);

        Assert.True(dir.TryAcquire(RoomSyncMode.StateSync, "room-new", 100, 1000, out var lease,
            slot => slot.Version == "v2"));
        Assert.Equal("2", lease.SlotId);

        // 只剩 v1 槽位：按 v2 过滤分配失败，且不占用槽位
        Assert.False(dir.TryAcquire(RoomSyncMode.StateSync, "room-new2", 101, 1000, out _,
            slot => slot.Version == "v2"));
        Assert.Equal(RoomSlotState.Idle, dir.Slots[0].State);
    }

    [Fact]
    public void AcquireConfirmRelease_Lifecycle()
    {
        var dir = new RoomDirectory();
        dir.AddSlot(Slot("1", 1));

        Assert.True(dir.TryAcquire(RoomSyncMode.StateSync, "room-a", 1000, 5000, out var lease));
        Assert.Equal("1", lease.SlotId);
        Assert.Equal("127.0.0.1", lease.Host);
        Assert.True(dir.IsRoomActive("room-a"));

        // 已占用，不能再分配同一 RoomId
        Assert.False(dir.TryAcquire(RoomSyncMode.StateSync, "room-a", 1001, 5000, out _));
        // 没有第二个槽位
        Assert.False(dir.TryAcquire(RoomSyncMode.StateSync, "room-b", 1001, 5000, out _));

        Assert.True(dir.Confirm("room-a", 1002));
        Assert.Equal(RoomSlotState.Occupied, dir.Slots[0].State);

        Assert.True(dir.Release("room-a", 1003, out var slot));
        Assert.Equal(RoomSlotState.Idle, slot!.State);
        Assert.False(dir.IsRoomActive("room-a"));

        // 回收后可再次分配（槽位复用）
        Assert.True(dir.TryAcquire(RoomSyncMode.StateSync, "room-b", 2000, 5000, out var lease2));
        Assert.Equal("room-b", lease2.RoomId);
    }

    [Fact]
    public void ModesAreIsolated()
    {
        var dir = new RoomDirectory();
        dir.AddSlot(Slot("state", 1, RoomSyncMode.StateSync));
        dir.AddSlot(Slot("frame", 2, RoomSyncMode.FrameSync));

        Assert.True(dir.TryAcquire(RoomSyncMode.StateSync, "s1", 100, 1000, out var stateLease));
        Assert.Equal("state", stateLease.SlotId);
        Assert.False(dir.TryAcquire(RoomSyncMode.StateSync, "s2", 100, 1000, out _));

        Assert.True(dir.TryAcquire(RoomSyncMode.FrameSync, "f1", 100, 1000, out var frameLease));
        Assert.Equal("frame", frameLease.SlotId);
    }

    [Fact]
    public void FrameSyncMultiRoomCapacity_RoundRobinsAndFills()
    {
        var dir = new RoomDirectory();
        // 一 Scene 三局：共享同一 Group 的 3 个槽位
        dir.AddSlot(Slot("10:0", 10, RoomSyncMode.FrameSync));
        dir.AddSlot(Slot("10:1", 10, RoomSyncMode.FrameSync));
        dir.AddSlot(Slot("10:2", 10, RoomSyncMode.FrameSync));

        Assert.True(dir.TryAcquire(RoomSyncMode.FrameSync, "r1", 100, 1000, out var l1));
        Assert.True(dir.TryAcquire(RoomSyncMode.FrameSync, "r2", 100, 1000, out var l2));
        Assert.True(dir.TryAcquire(RoomSyncMode.FrameSync, "r3", 100, 1000, out var l3));
        Assert.False(dir.TryAcquire(RoomSyncMode.FrameSync, "r4", 100, 1000, out _));

        Assert.NotEqual(l1.SlotId, l2.SlotId);
        Assert.NotEqual(l2.SlotId, l3.SlotId);
        Assert.Equal(3, dir.Count(RoomSyncMode.FrameSync, RoomSlotState.Reserved));
    }

    [Fact]
    public void ReservedExpired_IsReclaimed()
    {
        var dir = new RoomDirectory();
        dir.AddSlot(Slot("1", 1));

        Assert.True(dir.TryAcquire(RoomSyncMode.StateSync, "room-a", 1000, 5000, out _));
        Assert.Equal(0, dir.ReclaimExpired(5999));
        Assert.Equal(1, dir.ReclaimExpired(6000));
        Assert.False(dir.IsRoomActive("room-a"));
        Assert.True(dir.TryAcquire(RoomSyncMode.StateSync, "room-b", 6001, 5000, out _));
    }

    [Fact]
    public void Occupied_IsNotReclaimedByExpiry()
    {
        var dir = new RoomDirectory();
        dir.AddSlot(Slot("1", 1));
        Assert.True(dir.TryAcquire(RoomSyncMode.StateSync, "room-a", 1000, 5000, out _));
        Assert.True(dir.Confirm("room-a", 1500));
        Assert.Equal(0, dir.ReclaimExpired(1_000_000));
        Assert.True(dir.IsRoomActive("room-a"));
    }

    [Fact]
    public void MarkSceneFaulted_RemovesAllSlotsOfScene_AndRecoverRestores()
    {
        var dir = new RoomDirectory();
        dir.AddSlot(Slot("10:0", 10, RoomSyncMode.FrameSync));
        dir.AddSlot(Slot("10:1", 10, RoomSyncMode.FrameSync));
        dir.AddSlot(Slot("11", 11, RoomSyncMode.StateSync));

        Assert.True(dir.TryAcquire(RoomSyncMode.FrameSync, "r1", 100, 1000, out _));
        Assert.True(dir.TryAcquire(RoomSyncMode.StateSync, "r2", 100, 1000, out _));

        var affected = dir.MarkSceneFaulted(10, 200);
        Assert.Equal(2, affected);
        Assert.False(dir.IsRoomActive("r1"));
        Assert.True(dir.IsRoomActive("r2")); // 其他 Scene 不受影响

        // Faulted 槽位不再分配
        Assert.False(dir.TryAcquire(RoomSyncMode.FrameSync, "r3", 201, 1000, out _));
        Assert.False(dir.TryAcquire(RoomSyncMode.FrameSync, "r4", 201, 1000, out _));

        var recovered = dir.RecoverScene(10, 300);
        Assert.Equal(2, recovered);
        Assert.True(dir.TryAcquire(RoomSyncMode.FrameSync, "r5", 301, 1000, out var lease));
        Assert.Equal(10u, lease.SceneId);
    }

    [Fact]
    public void DuplicateSlotId_Throws()
    {
        var dir = new RoomDirectory();
        dir.AddSlot(Slot("1", 1));
        Assert.Throws<ArgumentException>(() => dir.AddSlot(Slot("1", 2)));
    }
}
