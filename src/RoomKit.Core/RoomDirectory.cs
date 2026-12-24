#nullable enable
using System;
using System.Collections.Generic;

namespace RoomKit
{
    public enum RoomSlotState
    {
        /// <summary>空闲，可被分配。</summary>
        Idle = 0,

        /// <summary>已分配给某局，等待 Room Scene 确认开局（有保留超时）。</summary>
        Reserved = 1,

        /// <summary>开局成功，正在使用，直到房间结束回收。</summary>
        Occupied = 2,

        /// <summary>所在 Scene 失联/异常，不再分配，等待恢复或运维处理。</summary>
        Faulted = 3,
    }

    /// <summary>
    /// 一个房间槽位 = 一次可并发对局的名额。
    /// - 状态同步：每个 Room Scene 配 1 个槽位（一 Scene 一局）；
    /// - 帧同步：每个 Room Scene 配 N 个槽位（一 Scene 多局），共享同一组 Host/Port，不同 RoomId。
    /// </summary>
    public sealed class RoomSlot
    {
        public string SlotId { get; set; } = string.Empty;

        public string SceneType { get; set; } = string.Empty;

        public uint SceneId { get; set; }

        /// <summary>客户端可访问的对外地址（机器 outerIP）。</summary>
        public string Host { get; set; } = string.Empty;

        /// <summary>Scene 对外端口（outer.port）。</summary>
        public int Port { get; set; }

        public RoomProtocol Protocol { get; set; }

        public RoomSyncMode SyncMode { get; set; }

        /// <summary>Room Scene 心跳上报的业务版本串（如发布清单 app|protocol|ruleset|configHash|syncMode），用于按版本分配。</summary>
        public string Version { get; set; } = string.Empty;

        public RoomSlotState State { get; internal set; } = RoomSlotState.Idle;

        /// <summary>当前占用/保留的 RoomId；空闲时为空字符串。</summary>
        public string CurrentRoomId { get; internal set; } = string.Empty;

        /// <summary>Reserved 状态的保留截止时刻（调用方传入的单调毫秒）。</summary>
        public long ReservedUntilMs { get; internal set; }

        public long ChangedAtMs { get; internal set; }
    }

    /// <summary>一次成功分配的槽位快照。</summary>
    public sealed class RoomLease
    {
        public string SlotId { get; internal set; } = string.Empty;

        public string RoomId { get; internal set; } = string.Empty;

        public string SceneType { get; internal set; } = string.Empty;

        public uint SceneId { get; internal set; }

        public string Host { get; internal set; } = string.Empty;

        public int Port { get; internal set; }

        public RoomProtocol Protocol { get; internal set; }

        public RoomSyncMode SyncMode { get; internal set; }
    }

    /// <summary>
    /// 房间槽位目录（纯逻辑，不依赖任何服务器框架）。
    /// 只在所属 Scene 的线程上使用，不加锁。
    /// 状态流转：Idle → Reserved → Occupied → Idle；Reserved 超时可被 ReclaimExpired 回收；
    /// Scene 失联用 MarkSceneFaulted 整体摘除，恢复用 RecoverScene。
    /// </summary>
    public sealed class RoomDirectory
    {
        private readonly List<RoomSlot> _slots = new List<RoomSlot>();
        private readonly Dictionary<string, RoomSlot> _bySlotId = new Dictionary<string, RoomSlot>(StringComparer.Ordinal);
        private readonly Dictionary<string, RoomSlot> _byRoomId = new Dictionary<string, RoomSlot>(StringComparer.Ordinal);
        private int _roundRobin;

        public IReadOnlyList<RoomSlot> Slots => _slots;

        public int Count(RoomSyncMode mode, RoomSlotState state)
        {
            var count = 0;
            for (var i = 0; i < _slots.Count; i++)
            {
                if (_slots[i].SyncMode == mode && _slots[i].State == state) count++;
            }

            return count;
        }

        /// <summary>添加槽位。SlotId 必须全局唯一。</summary>
        public void AddSlot(RoomSlot slot)
        {
            if (slot == null) throw new ArgumentNullException(nameof(slot));
            Guard.NotEmpty(slot.SlotId, nameof(slot.SlotId));
            Guard.NotEmpty(slot.SceneType, nameof(slot.SceneType));
            Guard.NotEmpty(slot.Host, nameof(slot.Host));
            if (slot.Port <= 0 || slot.Port > 65535) throw new ArgumentOutOfRangeException(nameof(slot.Port));
            if (_bySlotId.ContainsKey(slot.SlotId)) throw new ArgumentException("SlotId 重复: " + slot.SlotId, nameof(slot));
            slot.State = RoomSlotState.Idle;
            slot.CurrentRoomId = string.Empty;
            slot.ReservedUntilMs = 0;
            _slots.Add(slot);
            _bySlotId[slot.SlotId] = slot;
        }

        public bool TryGetSlot(string slotId, out RoomSlot? slot)
        {
            return _bySlotId.TryGetValue(slotId ?? string.Empty, out slot);
        }

        public bool TryGetByRoomId(string roomId, out RoomSlot? slot)
        {
            return _byRoomId.TryGetValue(roomId ?? string.Empty, out slot);
        }

        public bool IsRoomActive(string roomId)
        {
            return !string.IsNullOrEmpty(roomId) && _byRoomId.ContainsKey(roomId);
        }

        /// <summary>
        /// 取一个空闲槽位并置为 Reserved。
        /// 同一 RoomId 已被占用、无可用槽位、参数非法时返回 false（参数为 null/空会抛 ArgumentException）。
        /// </summary>
        public bool TryAcquire(RoomSyncMode mode, string roomId, long nowMs, long reserveTtlMs, out RoomLease lease,
            Func<RoomSlot, bool>? slotFilter = null)
        {
            lease = null!;
            Guard.NotEmpty(roomId, nameof(roomId));
            if (reserveTtlMs <= 0) throw new ArgumentOutOfRangeException(nameof(reserveTtlMs));
            if (_byRoomId.ContainsKey(roomId)) return false;
            if (_slots.Count == 0) return false;

            for (var i = 0; i < _slots.Count; i++)
            {
                var index = (_roundRobin + i) % _slots.Count;
                var slot = _slots[index];
                if (slot.SyncMode != mode || slot.State != RoomSlotState.Idle) continue;
                if (slotFilter != null && !slotFilter(slot)) continue;

                slot.State = RoomSlotState.Reserved;
                slot.CurrentRoomId = roomId;
                slot.ReservedUntilMs = nowMs + reserveTtlMs;
                slot.ChangedAtMs = nowMs;
                _byRoomId[roomId] = slot;
                _roundRobin = (index + 1) % _slots.Count;
                lease = ToLease(slot);
                return true;
            }

            return false;
        }

        /// <summary>按指定 SlotId 取空闲槽位置为 Reserved（大厅按房间维度精确分配时使用）。</summary>
        public bool TryAcquireSlot(string slotId, string roomId, long nowMs, long reserveTtlMs, out RoomLease lease)
        {
            lease = null!;
            Guard.NotEmpty(slotId, nameof(slotId));
            Guard.NotEmpty(roomId, nameof(roomId));
            if (reserveTtlMs <= 0) throw new ArgumentOutOfRangeException(nameof(reserveTtlMs));
            if (_byRoomId.ContainsKey(roomId)) return false;
            if (!_bySlotId.TryGetValue(slotId, out var slot)) return false;
            if (slot.State != RoomSlotState.Idle) return false;

            slot.State = RoomSlotState.Reserved;
            slot.CurrentRoomId = roomId;
            slot.ReservedUntilMs = nowMs + reserveTtlMs;
            slot.ChangedAtMs = nowMs;
            _byRoomId[roomId] = slot;
            lease = ToLease(slot);
            return true;
        }

        /// <summary>移除槽位（战斗服下线时）。仍占用时先断开 RoomId 映射。</summary>
        public bool RemoveSlot(string slotId)
        {
            if (string.IsNullOrEmpty(slotId) || !_bySlotId.TryGetValue(slotId, out var slot)) return false;
            if (!string.IsNullOrEmpty(slot.CurrentRoomId)) _byRoomId.Remove(slot.CurrentRoomId);
            _bySlotId.Remove(slotId);
            _slots.Remove(slot);
            return true;
        }

        /// <summary>Room Scene 确认开局成功：Reserved → Occupied。</summary>
        public bool Confirm(string roomId, long nowMs)
        {
            if (string.IsNullOrEmpty(roomId)) return false;
            if (!_byRoomId.TryGetValue(roomId, out var slot)) return false;
            if (slot.State != RoomSlotState.Reserved) return false;
            slot.State = RoomSlotState.Occupied;
            slot.ReservedUntilMs = 0;
            slot.ChangedAtMs = nowMs;
            return true;
        }

        /// <summary>回收某局占用的槽位：任意非空闲状态 → Idle。</summary>
        public bool Release(string roomId, long nowMs, out RoomSlot? slot)
        {
            slot = null;
            if (string.IsNullOrEmpty(roomId)) return false;
            if (!_byRoomId.TryGetValue(roomId, out slot)) return false;
            _byRoomId.Remove(roomId);
            if (slot.State == RoomSlotState.Faulted) return true; // 保留 Faulted 标记，只断开 RoomId 映射
            slot.State = RoomSlotState.Idle;
            slot.CurrentRoomId = string.Empty;
            slot.ReservedUntilMs = 0;
            slot.ChangedAtMs = nowMs;
            return true;
        }

        /// <summary>回收所有已超时的 Reserved 槽位，返回回收数量。</summary>
        public int ReclaimExpired(long nowMs)
        {
            var count = 0;
            for (var i = 0; i < _slots.Count; i++)
            {
                var slot = _slots[i];
                if (slot.State != RoomSlotState.Reserved) continue;
                if (slot.ReservedUntilMs > nowMs) continue;

                if (!string.IsNullOrEmpty(slot.CurrentRoomId)) _byRoomId.Remove(slot.CurrentRoomId);
                slot.State = RoomSlotState.Idle;
                slot.CurrentRoomId = string.Empty;
                slot.ReservedUntilMs = 0;
                slot.ChangedAtMs = nowMs;
                count++;
            }

            return count;
        }

        /// <summary>
        /// 某个 Scene 失联：它名下所有槽位置为 Faulted（不再分配），返回受影响槽位数。
        /// 正在跑的房间由上层决定是否通知客户端 / 清理，槽位不会自动回到 Idle。
        /// </summary>
        public int MarkSceneFaulted(uint sceneId, long nowMs)
        {
            var count = 0;
            for (var i = 0; i < _slots.Count; i++)
            {
                var slot = _slots[i];
                if (slot.SceneId != sceneId || slot.State == RoomSlotState.Faulted) continue;

                if (!string.IsNullOrEmpty(slot.CurrentRoomId))
                {
                    var roomId = slot.CurrentRoomId;
                    _byRoomId.Remove(roomId);
                    slot.CurrentRoomId = string.Empty;
                }

                slot.State = RoomSlotState.Faulted;
                slot.ReservedUntilMs = 0;
                slot.ChangedAtMs = nowMs;
                count++;
            }

            return count;
        }

        /// <summary>Scene 恢复（或运维处理后）：该 Scene 的 Faulted 槽位回到 Idle。</summary>
        public int RecoverScene(uint sceneId, long nowMs)
        {
            var count = 0;
            for (var i = 0; i < _slots.Count; i++)
            {
                var slot = _slots[i];
                if (slot.SceneId != sceneId || slot.State != RoomSlotState.Faulted) continue;
                slot.State = RoomSlotState.Idle;
                slot.ChangedAtMs = nowMs;
                count++;
            }

            return count;
        }

        private static RoomLease ToLease(RoomSlot slot)
        {
            return new RoomLease
            {
                SlotId = slot.SlotId,
                RoomId = slot.CurrentRoomId,
                SceneType = slot.SceneType,
                SceneId = slot.SceneId,
                Host = slot.Host,
                Port = slot.Port,
                Protocol = slot.Protocol,
                SyncMode = slot.SyncMode,
            };
        }
    }
}
