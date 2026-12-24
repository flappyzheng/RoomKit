#nullable enable
using System;
using System.Collections.Generic;

namespace RoomKit
{
    /// <summary>Room Scene 上报给 Game 的容量摘要（启动注册 / 周期心跳共用）。</summary>
    public sealed class RoomSceneReport
    {
        public uint SceneId { get; set; }

        public string SceneType { get; set; } = string.Empty;

        public RoomSyncMode SyncMode { get; set; }

        /// <summary>本 Scene 可承载的最大房间数。</summary>
        public int Capacity { get; set; } = 1;

        /// <summary>当前正在运行的房间数。</summary>
        public int ActiveRooms { get; set; }

        public string Version { get; set; } = string.Empty;
    }

    /// <summary>Game 侧维护的一个 Room Scene 租约（纯数据）。</summary>
    public sealed class RoomSceneLease
    {
        public uint SceneId { get; internal set; }

        public string SceneType { get; internal set; } = string.Empty;

        public RoomSyncMode SyncMode { get; internal set; }

        public int Capacity { get; internal set; }

        public int ActiveRooms { get; internal set; }

        public string Version { get; internal set; } = string.Empty;

        /// <summary>Scene 主动上报容量 0（排空/下线中）：不再分配新房间，心跳继续续约等待在途房间结束。</summary>
        public bool Draining => Capacity <= 0;

        public long RegisteredAtMs { get; internal set; }

        public long LastHeartbeatMs { get; internal set; }

        public long LeaseExpiresAtMs { get; internal set; }

        /// <summary>租约过期后置为 true；下一次 Heartbeat 到达时恢复为 false。</summary>
        public bool IsFaulted { get; internal set; }
    }

    /// <summary>
    /// Room Scene 租约表（纯逻辑，不依赖服务器框架）。
    /// Room Scene 启动后上报容量摘要并周期心跳续约；Game 侧在 <see cref="SweepExpired"/> 中
    /// 把超时 Scene 标记为 Faulted，由上层联动 <see cref="RoomDirectory.MarkSceneFaulted"/> 与业务事件。
    /// 只在所属 Game Scene 线程上使用，不加锁。
    /// </summary>
    public sealed class RoomSceneHealthTable
    {
        private readonly Dictionary<uint, RoomSceneLease> _leases = new Dictionary<uint, RoomSceneLease>();

        public int Count => _leases.Count;

        public IEnumerable<RoomSceneLease> Leases => _leases.Values;

        public bool TryGet(uint sceneId, out RoomSceneLease? lease)
        {
            return _leases.TryGetValue(sceneId, out lease);
        }

        /// <summary>
        /// 处理一次 Room Scene 上报（首次即注册，之后即续约）。
        /// isNew=true 表示该 Scene 首次进入租约表；recovered=true 表示从 Faulted 恢复。
        /// </summary>
        public RoomSceneLease Heartbeat(RoomSceneReport report, long nowMs, long leaseTtlMs, out bool isNew, out bool recovered)
        {
            if (report == null) throw new ArgumentNullException(nameof(report));
            if (report.SceneId == 0) throw new ArgumentOutOfRangeException(nameof(report), "SceneId 不能为 0");
            Guard.NotEmpty(report.SceneType, nameof(report.SceneType));
            if (report.Capacity < 0) throw new ArgumentOutOfRangeException(nameof(report), "Capacity 不能小于 0");
            if (report.ActiveRooms < 0) throw new ArgumentOutOfRangeException(nameof(report), "ActiveRooms 不能小于 0");
            if (leaseTtlMs <= 0) throw new ArgumentOutOfRangeException(nameof(leaseTtlMs));

            var version = report.Version ?? string.Empty;

            if (_leases.TryGetValue(report.SceneId, out var lease))
            {
                isNew = false;
                recovered = lease.IsFaulted;
                lease.SceneType = report.SceneType;
                lease.SyncMode = report.SyncMode;
                lease.Capacity = report.Capacity;
                lease.ActiveRooms = report.ActiveRooms;
                lease.Version = version;
                lease.LastHeartbeatMs = nowMs;
                lease.LeaseExpiresAtMs = nowMs + leaseTtlMs;
                lease.IsFaulted = false;
                return lease;
            }

            isNew = true;
            recovered = false;
            lease = new RoomSceneLease
            {
                SceneId = report.SceneId,
                SceneType = report.SceneType,
                SyncMode = report.SyncMode,
                Capacity = report.Capacity,
                ActiveRooms = report.ActiveRooms,
                Version = version,
                RegisteredAtMs = nowMs,
                LastHeartbeatMs = nowMs,
                LeaseExpiresAtMs = nowMs + leaseTtlMs,
                IsFaulted = false,
            };
            _leases[report.SceneId] = lease;
            return lease;
        }

        /// <summary>
        /// 回收租约到期的 Scene：标记 IsFaulted=true 并写入 expired。已 Faulted 的不会重复上报。
        /// 返回本次新超时的 Scene 数量。
        /// </summary>
        public int SweepExpired(long nowMs, out IReadOnlyList<RoomSceneLease> expired)
        {
            List<RoomSceneLease>? list = null;

            foreach (var lease in _leases.Values)
            {
                if (lease.IsFaulted || nowMs < lease.LeaseExpiresAtMs) continue;

                lease.IsFaulted = true;
                list ??= new List<RoomSceneLease>();
                list.Add(lease);
            }

            if (list == null)
            {
                expired = Array.Empty<RoomSceneLease>();
                return 0;
            }

            expired = list;
            return list.Count;
        }

        public bool Remove(uint sceneId)
        {
            return _leases.Remove(sceneId);
        }

        public void Clear()
        {
            _leases.Clear();
        }
    }
}
