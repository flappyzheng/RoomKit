using System;
using System.Collections.Generic;
using Fantasy;
using Fantasy.ConfigTable;
using Fantasy.Entitas;
using Fantasy.Exceptions;
using Fantasy.Network;
using Fantasy.Tasks;

namespace RoomKit.Fantasy
{
    /// <summary>一次成功分配的结果：客户端直连 Room Scene 所需的全部信息。</summary>
    public sealed class RoomAllocation
    {
        public string RoomId { get; set; } = string.Empty;

        public string Host { get; set; } = string.Empty;

        public int Port { get; set; }

        public RoomProtocol Protocol { get; set; }

        public RoomSyncMode SyncMode { get; set; }

        public int TickMs { get; set; }

        /// <summary>与申请时 playerIds 顺序一一对应的票据。</summary>
        public string[] Tickets { get; set; } = Array.Empty<string>();
    }

    /// <summary>AllocateAsync 的结果：Ok=false 时 ErrorCode/Message 说明原因。</summary>
    public sealed class RoomAllocationResult
    {
        public bool Ok { get; set; }

        public uint ErrorCode { get; set; }

        public string Message { get; set; } = string.Empty;

        public RoomAllocation? Allocation { get; set; }

        public static RoomAllocationResult Fail(uint errorCode, string message)
        {
            return new RoomAllocationResult { Ok = false, ErrorCode = errorCode, Message = message };
        }

        public static RoomAllocationResult Success(RoomAllocation allocation)
        {
            return new RoomAllocationResult { Ok = true, ErrorCode = 0, Allocation = allocation };
        }
    }

    /// <summary>房间结束通知（Game 侧业务可订阅它做结算等）。</summary>
    public sealed class RoomClosedEvent
    {
        public string RoomId { get; set; } = string.Empty;

        public RoomEndReason Reason { get; set; }

        public byte[]? ResultPayload { get; set; }
    }

    /// <summary>Room Scene 心跳超时被自动摘除时触发的业务事件。</summary>
    public sealed class RoomSceneFaultEvent
    {
        public uint SceneId { get; set; }

        public string SceneType { get; set; } = string.Empty;

        public string Version { get; set; } = string.Empty;

        public int Capacity { get; set; }

        public int ActiveRooms { get; set; }

        public long LastHeartbeatMs { get; set; }

        public long FaultedAtMs { get; set; }
    }

    /// <summary>
    /// Game Scene 上的分房目录（Scene 组件，Entity）：
    /// - 启动时把 Fantasy.jsonc 里的 Room Scene 登记成槽位（状态同步一 Scene 1 槽；帧同步一 Scene N 槽）；
    /// - AllocateAsync：选空槽 → 调 Room Scene 开局 → 签发每人一张票据 → 返回地址+票据；
    /// - 收到 Room 回推的 R2G_RoomClosedRequest 时回收槽位并触发 RoomClosed 事件。
    /// 所有方法在 Game Scene 线程上调用，不加锁。
    /// </summary>
    public sealed class FantasyRoomDirectory : Entity
    {
        private readonly RoomDirectory _directory = new RoomDirectory();
        private readonly RoomSceneHealthTable _sceneHealth = new RoomSceneHealthTable();
        private readonly Dictionary<uint, UInt128> _scenePeerIds = new Dictionary<uint, UInt128>();
        private RoomTicketCodec _tickets = null!;
        private long _ticketTtlMs = 300_000;
        private long _reserveTtlMs = 10_000;
        private long _sceneLeaseTtlMs = 10_000;
        private long _sweepTimerId;
        private bool _initialized;

        public bool IsInitialized => _initialized;

        public RoomDirectory Directory => _directory;

        /// <summary>Room Scene 心跳租约表（Game 侧健康状态，可用于监控/诊断）。</summary>
        public RoomSceneHealthTable SceneHealth => _sceneHealth;

        /// <summary>Room Scene 心跳租约有效期（毫秒）。</summary>
        public long SceneLeaseTtlMs => _sceneLeaseTtlMs;

        /// <summary>房间结束（R2G_RoomClosedRequest）时在 Game Scene 线程触发。</summary>
        public event Action<FantasyRoomDirectory, RoomClosedEvent>? RoomClosed;

        /// <summary>Room Scene 首次注册或心跳恢复时触发（槽位已就绪）。</summary>
        public event Action<FantasyRoomDirectory, RoomSceneLease>? SceneOnline;

        /// <summary>Room Scene 心跳租约超时、槽位已被自动置为 Faulted 时触发。</summary>
        public event Action<FantasyRoomDirectory, RoomSceneFaultEvent>? SceneFaulted;

        /// <param name="gameScene">所属 Game Scene。</param>
        /// <param name="tickets">与 Room Scene 共享密钥的票据编解码器。</param>
        /// <param name="ticketTtlMs">票据有效期（毫秒），默认 300 秒。</param>
        /// <param name="reserveTtlMs">槽位 Reserved 保留超时（毫秒），默认 10 秒。</param>
        /// <param name="sceneLeaseTtlMs">Room Scene 心跳租约有效期（毫秒），默认 10 秒（配合 3 秒心跳，断线 15 秒内自动摘除）。</param>
        /// <param name="sweepIntervalMs">定时巡检间隔（毫秒），默认 1 秒。</param>
        public void Initialize(Scene gameScene, RoomTicketCodec tickets, long ticketTtlMs = 300_000, long reserveTtlMs = 10_000,
            long sceneLeaseTtlMs = 10_000, int sweepIntervalMs = 1_000)
        {
            if (_initialized) throw new InvalidOperationException("FantasyRoomDirectory 已经初始化");
            if (gameScene == null) throw new ArgumentNullException(nameof(gameScene));
            if (tickets == null) throw new ArgumentNullException(nameof(tickets));
            if (ticketTtlMs <= 0) throw new ArgumentOutOfRangeException(nameof(ticketTtlMs));
            if (reserveTtlMs <= 0) throw new ArgumentOutOfRangeException(nameof(reserveTtlMs));
            if (sceneLeaseTtlMs <= 0) throw new ArgumentOutOfRangeException(nameof(sceneLeaseTtlMs));
            if (sweepIntervalMs <= 0) throw new ArgumentOutOfRangeException(nameof(sweepIntervalMs));

            _tickets = tickets;
            _ticketTtlMs = ticketTtlMs;
            _reserveTtlMs = reserveTtlMs;
            _sceneLeaseTtlMs = sceneLeaseTtlMs;
            _initialized = true;
            _sweepTimerId = gameScene.TimerScheduler.RepeatedTimer(sweepIntervalMs, SweepExpiredTimer);
        }

        /// <summary>停掉巡检定时器（Scene 销毁 / 测试清理时调用，可重复调用）。</summary>
        public void Shutdown()
        {
            if (_sweepTimerId != 0 && Scene != null)
            {
                var timerId = _sweepTimerId;
                _sweepTimerId = 0;
                Scene.TimerScheduler.Remove(ref timerId);
            }

            _initialized = false;
        }

        /// <summary>
        /// 把一个 Room Scene 登记成槽位：
        /// 状态同步（一 Scene 一局）capacity 传 1；帧同步（一 Scene 多局）按单 Scene 压测上限传 N。
        /// </summary>
        public void RegisterScene(SceneConfig scene, RoomSyncMode mode, int capacity = 1, string version = "")
        {
            EnsureInitialized();
            if (scene == null) throw new ArgumentNullException(nameof(scene));
            if (capacity <= 0) throw new ArgumentOutOfRangeException(nameof(capacity));
            if (scene.OuterPort <= 0) throw new ArgumentException("Scene 没有配置 outer.port: id=" + scene.Id, nameof(scene));

            var protocol = ParseProtocol(scene.NetworkProtocol, scene.Id);
            var process = Config.Server.GetProcess(scene.ProcessConfigId);
            var machine = Config.Server.GetMachine(process.MachineId);
            if (string.IsNullOrEmpty(machine.OuterIP)) throw new InvalidOperationException("机器没有配置 outerIP: machine=" + machine.Id);

            _scenePeerIds[scene.Id] = scene.PeerId;

            for (var i = 0; i < capacity; i++)
            {
                _directory.AddSlot(new RoomSlot
                {
                    SlotId = capacity == 1 ? scene.Id.ToString() : scene.Id + ":" + i,
                    SceneType = scene.SceneType,
                    SceneId = scene.Id,
                    Host = machine.OuterIP,
                    Port = scene.OuterPort,
                    Protocol = protocol,
                    SyncMode = mode,
                    Version = version ?? string.Empty,
                });
            }
        }

        /// <summary>按 Scene type 把所有配了 outer 的 Scene 登记成槽位。</summary>
        public void RegisterScenes(string sceneType, RoomSyncMode mode, int capacityPerScene = 1, string version = "")
        {
            EnsureInitialized();
            Guard(sceneType);
            var scenes = Config.Server.GetSceneBySceneType(sceneType);
            if (scenes == null) return;
            for (var i = 0; i < scenes.Count; i++) RegisterScene(scenes[i], mode, capacityPerScene, version);
        }

        /// <summary>
        /// 分配一局：选空槽 → Room Scene 开局 → 签发每人一张票据。
        /// 失败时槽位会被释放（Scene 断开则整体 Faulted），不会泄漏。
        /// </summary>
        /// <param name="requiredVersion">非空时只分配心跳上报 Version 完全一致的槽位（业务发布清单严格匹配）。</param>
        /// <param name="slotFilter">可选槽位过滤（业务按版本/自定义属性挑选，两者同时生效）。</param>
        public async FTask<RoomAllocationResult> AllocateAsync(
            RoomSyncMode mode,
            string roomId,
            IReadOnlyList<long> playerIds,
            long seed,
            int tickMs = 50,
            byte[]? startPayload = null,
            int maxPlayers = 0,
            long nowMs = 0,
            string? requiredVersion = null,
            Func<RoomSlot, bool>? slotFilter = null)
        {
            EnsureInitialized();
            if (string.IsNullOrEmpty(roomId)) return RoomAllocationResult.Fail(RoomErrorCode.InvalidRequest, "RoomId 不能为空");
            if (playerIds == null || playerIds.Count == 0) return RoomAllocationResult.Fail(RoomErrorCode.InvalidRequest, "playerIds 不能为空");
            if (tickMs <= 0) tickMs = 50;

            var now = nowMs > 0 ? nowMs : Environment.TickCount64;
            _directory.ReclaimExpired(now);

            Func<RoomSlot, bool>? filter = null;
            if (!string.IsNullOrEmpty(requiredVersion) || slotFilter != null)
            {
                var version = requiredVersion ?? string.Empty;
                filter = slot =>
                {
                    if (requiredVersion != null && !string.Equals(slot.Version, version, StringComparison.Ordinal)) return false;
                    return slotFilter == null || slotFilter(slot);
                };
            }

            if (!_directory.TryAcquire(mode, roomId, now, _reserveTtlMs, out var lease, filter))
            {
                return RoomAllocationResult.Fail(RoomErrorCode.NoCapacity, "没有空闲房间槽位");
            }

            if (!TryGetScenePeerId(lease.SceneId, out var scenePeerId))
            {
                _directory.Release(roomId, now, out _);
                return RoomAllocationResult.Fail(RoomErrorCode.SceneUnreachable, "取 Scene 配置失败");
            }

            var request = new G2R_CreateRoomRequest
            {
                RoomId = roomId,
                SyncMode = (int)mode,
                TickMs = tickMs,
                Seed = seed,
                StartPayload = startPayload,
                MaxPlayers = maxPlayers > 0 ? maxPlayers : playerIds.Count,
                FromSceneId = (int)(Scene?.SceneConfigId ?? 0),
            };
            for (var i = 0; i < playerIds.Count; i++) request.PlayerIds.Add(playerIds[i]);

            var scene = Scene;
            if (scene == null)
            {
                _directory.Release(roomId, now, out _);
                return RoomAllocationResult.Fail(RoomErrorCode.SceneUnreachable, "Game Scene 不可用");
            }

            IPeerResponse result;
            try
            {
                result = await scene.PeerMessenger.Call(scenePeerId, request);
            }
            catch (PeerDisconnectedException e)
            {
                _directory.MarkSceneFaulted(lease.SceneId, now);
                Log.Warning($"[RoomKit] 分配房间失败（Room Scene 断开）room={roomId} scene={lease.SceneId}: {e.Message}");
                return RoomAllocationResult.Fail(RoomErrorCode.SceneUnreachable, "房间服务不可用");
            }
            catch (TimeoutException e)
            {
                _directory.Release(roomId, now, out _);
                Log.Warning($"[RoomKit] 分配房间超时 room={roomId} scene={lease.SceneId}: {e.Message}");
                return RoomAllocationResult.Fail(RoomErrorCode.SceneUnreachable, "房间服务超时");
            }
            catch (Exception e)
            {
                _directory.Release(roomId, now, out _);
                Log.Warning($"[RoomKit] 分配房间异常 room={roomId} scene={lease.SceneId}: {e.Message}");
                return RoomAllocationResult.Fail(RoomErrorCode.SceneUnreachable, "房间服务异常");
            }

            var errorCode = result.ErrorCode;
            var ok = errorCode == 0 && result is R2G_CreateRoomResponse;
            if (result is IDisposable disposable) disposable.Dispose();

            if (!ok)
            {
                _directory.Release(roomId, now, out _);
                var code = errorCode != 0 ? errorCode : RoomErrorCode.SceneUnreachable;
                Log.Warning($"[RoomKit] Room Scene 拒绝开局 room={roomId} scene={lease.SceneId} code={code}");
                return RoomAllocationResult.Fail(code, "房间开局失败");
            }

            _directory.Confirm(roomId, now);

            var tickets = new string[playerIds.Count];
            for (var i = 0; i < playerIds.Count; i++)
            {
                tickets[i] = _tickets.Issue(new RoomTicketClaims
                {
                    RoomId = roomId,
                    PlayerId = playerIds[i],
                    Seat = i,
                    SceneType = lease.SceneType,
                    SceneId = lease.SceneId,
                    SyncMode = mode,
                }, _ticketTtlMs);
            }

            return RoomAllocationResult.Success(new RoomAllocation
            {
                RoomId = roomId,
                Host = lease.Host,
                Port = lease.Port,
                Protocol = lease.Protocol,
                SyncMode = mode,
                TickMs = tickMs,
                Tickets = tickets,
            });
        }

        /// <summary>Room 侧回推房间结束：回收槽位并触发 RoomClosed 事件。</summary>
        public void HandleRoomClosed(string roomId, RoomEndReason reason, byte[]? resultPayload)
        {
            if (!_initialized || string.IsNullOrEmpty(roomId)) return;
            var now = Environment.TickCount64;
            var released = _directory.Release(roomId, now, out _);
            if (!released)
            {
                Log.Warning($"[RoomKit] 收到未知/已回收房间的结束通知 room={roomId}");
            }

            RoomClosed?.Invoke(this, new RoomClosedEvent
            {
                RoomId = roomId,
                Reason = reason,
                ResultPayload = resultPayload,
            });
        }

        /// <summary>主动请求 Room Scene 关闭房间（排空 / 运维）。</summary>
        public async FTask<uint> CloseRoomAsync(string roomId, RoomEndReason reason = RoomEndReason.ClosedByServer)
        {
            EnsureInitialized();
            if (string.IsNullOrEmpty(roomId)) return RoomErrorCode.InvalidRequest;
            if (!_directory.TryGetByRoomId(roomId, out var slot) || slot == null) return RoomErrorCode.RoomNotFound;

            if (!TryGetScenePeerId(slot.SceneId, out var scenePeerId)) return RoomErrorCode.SceneUnreachable;

            try
            {
                var request = new G2R_CloseRoomRequest { RoomId = roomId, Reason = (int)reason };
                if (Scene == null) return RoomErrorCode.SceneUnreachable;
                var result = await Scene.PeerMessenger.Call(scenePeerId, request);
                var code = result.ErrorCode;
                if (result is IDisposable disposable) disposable.Dispose();
                return code;
            }
            catch (PeerDisconnectedException)
            {
                _directory.MarkSceneFaulted(slot.SceneId, Environment.TickCount64);
                return RoomErrorCode.SceneUnreachable;
            }
            catch (TimeoutException)
            {
                return RoomErrorCode.SceneUnreachable;
            }
            catch (Exception)
            {
                return RoomErrorCode.SceneUnreachable;
            }
        }

        /// <summary>
        /// Room Scene 启动注册 / 周期心跳（R2G_RoomSceneHeartbeatRequest）：
        /// - 首次上报自动登记租约并补齐槽位（无需重启 Game）；
        /// - 后续心跳续约；从 Faulted 恢复时自动把槽位恢复为 Idle 并触发 SceneOnline；
        /// - 容量/模式/地址配置变化时重建该 Scene 的槽位。
        /// </summary>
        public uint HandleSceneHeartbeat(uint sceneId, string? sceneType, RoomSyncMode syncMode, int capacity, int activeRooms, string? version, long nowMs = 0)
        {
            if (!_initialized) return RoomErrorCode.RoomUnavailable;
            if (sceneId == 0 || capacity < 0 || capacity > 4096) return RoomErrorCode.InvalidRequest;

            if (!Config.Server.TryGetScene(sceneId, out var sceneConfig) || sceneConfig == null)
            {
                Log.Warning($"[RoomKit] 收到未配置 Room Scene 的心跳 scene={sceneId}");
                return RoomErrorCode.SceneUnreachable;
            }

            if (string.IsNullOrEmpty(sceneType)) sceneType = sceneConfig.SceneType;
            if (string.IsNullOrEmpty(sceneType)) return RoomErrorCode.InvalidRequest;

            RoomProtocol protocol;
            string host;
            try
            {
                protocol = ParseProtocol(sceneConfig.NetworkProtocol, sceneConfig.Id);
                var process = Config.Server.GetProcess(sceneConfig.ProcessConfigId);
                var machine = Config.Server.GetMachine(process.MachineId);
                if (string.IsNullOrEmpty(machine.OuterIP)) return RoomErrorCode.SceneUnreachable;
                host = machine.OuterIP;
            }
            catch (Exception e)
            {
                Log.Warning($"[RoomKit] Room Scene 配置异常 scene={sceneId}: {e.Message}");
                return RoomErrorCode.SceneUnreachable;
            }

            if (sceneConfig.OuterPort <= 0) return RoomErrorCode.SceneUnreachable;

            var now = nowMs > 0 ? nowMs : Environment.TickCount64;
            var lease = _sceneHealth.Heartbeat(new RoomSceneReport
            {
                SceneId = sceneId,
                SceneType = sceneType,
                SyncMode = syncMode,
                Capacity = capacity,
                ActiveRooms = activeRooms,
                Version = version ?? string.Empty,
            }, now, _sceneLeaseTtlMs, out var isNew, out var recovered);

            _scenePeerIds[sceneId] = sceneConfig.PeerId;
            ReconcileSceneSlots(sceneId, sceneType, syncMode, host, sceneConfig.OuterPort, protocol, capacity, recovered, now, version ?? string.Empty);

            if (isNew || recovered)
            {
                Log.Info($"[RoomKit] Room Scene 上线 scene={sceneId} type={sceneType} mode={syncMode} capacity={capacity} recovered={recovered}");
                SceneOnline?.Invoke(this, lease);
            }

            return RoomErrorCode.Success;
        }

        /// <summary>回收超时的 Reserved 槽位 + 心跳超时的 Room Scene 槽位；返回本次处理的数量。</summary>
        public int SweepExpired()
        {
            if (!_initialized) return 0;
            var now = Environment.TickCount64;
            var reclaimed = _directory.ReclaimExpired(now);
            var faulted = _sceneHealth.SweepExpired(now, out var expiredLeases);

            for (var i = 0; i < expiredLeases.Count; i++)
            {
                var lease = expiredLeases[i];
                var affected = _directory.MarkSceneFaulted(lease.SceneId, now);
                Log.Warning($"[RoomKit] Room Scene 心跳超时摘除 scene={lease.SceneId} type={lease.SceneType} slots={affected} lastHeartbeat={lease.LastHeartbeatMs}ms");
                SceneFaulted?.Invoke(this, new RoomSceneFaultEvent
                {
                    SceneId = lease.SceneId,
                    SceneType = lease.SceneType,
                    Version = lease.Version,
                    Capacity = lease.Capacity,
                    ActiveRooms = lease.ActiveRooms,
                    LastHeartbeatMs = lease.LastHeartbeatMs,
                    FaultedAtMs = now,
                });
            }

            return reclaimed + faulted;
        }

        /// <summary>手动回收某个 RoomId 的槽位（异常兜底/运维）。</summary>
        public bool ReleaseRoom(string roomId)
        {
            if (!_initialized || string.IsNullOrEmpty(roomId)) return false;
            return _directory.Release(roomId, Environment.TickCount64, out _);
        }

        /// <summary>把某个 Faulted 的 Scene 恢复成可用。</summary>
        public int RecoverScene(uint sceneId)
        {
            if (!_initialized) return 0;
            return _directory.RecoverScene(sceneId, Environment.TickCount64);
        }

        private void EnsureInitialized()
        {
            if (!_initialized) throw new InvalidOperationException("FantasyRoomDirectory 尚未 Initialize");
        }

        private void SweepExpiredTimer()
        {
            if (!_initialized || Scene == null || Scene.IsDisposed) return;
            SweepExpired();
        }

        private bool TryGetScenePeerId(uint sceneId, out UInt128 peerId)
        {
            if (_scenePeerIds.TryGetValue(sceneId, out peerId)) return true;

            if (Config.Server.TryGetScene(sceneId, out var sceneConfig) && sceneConfig != null)
            {
                peerId = sceneConfig.PeerId;
                _scenePeerIds[sceneId] = peerId;
                return true;
            }

            peerId = default;
            return false;
        }

        private void ReconcileSceneSlots(uint sceneId, string sceneType, RoomSyncMode syncMode, string host, int port,
            RoomProtocol protocol, int capacity, bool recoverFaulted, long nowMs, string version)
        {
            var existing = new List<RoomSlot>();
            var slots = _directory.Slots;
            for (var i = 0; i < slots.Count; i++)
            {
                if (slots[i].SceneId == sceneId) existing.Add(slots[i]);
            }

            var matches = existing.Count == capacity;
            if (matches)
            {
                for (var i = 0; i < existing.Count; i++)
                {
                    var slot = existing[i];
                    if (slot.SceneType != sceneType || slot.SyncMode != syncMode || slot.Host != host ||
                        slot.Port != port || slot.Protocol != protocol)
                    {
                        matches = false;
                        break;
                    }
                }
            }

            if (matches)
            {
                // 版本串可能随发布升级变化：槽位结构不变时原地更新版本，不重建（避免打断在途对局）
                for (var i = 0; i < existing.Count; i++)
                {
                    if (!string.Equals(existing[i].Version, version, StringComparison.Ordinal)) existing[i].Version = version;
                }

                if (recoverFaulted) _directory.RecoverScene(sceneId, nowMs);
                return;
            }

            if (existing.Count > 0)
            {
                Log.Warning($"[RoomKit] Room Scene 上报容量/配置变化，重建槽位 scene={sceneId} old={existing.Count} new={capacity}");
                for (var i = 0; i < existing.Count; i++)
                {
                    _directory.RemoveSlot(existing[i].SlotId);
                }
            }

            if (capacity == 0)
            {
                Log.Info($"[RoomKit] Room Scene 进入排空/下线状态，槽位已摘除 scene={sceneId}");
                return;
            }

            for (var i = 0; i < capacity; i++)
            {
                _directory.AddSlot(new RoomSlot
                {
                    SlotId = capacity == 1 ? sceneId.ToString() : sceneId + ":" + i,
                    SceneType = sceneType,
                    SceneId = sceneId,
                    Host = host,
                    Port = port,
                    Protocol = protocol,
                    SyncMode = syncMode,
                    Version = version,
                });
            }
        }

        private static void Guard(string value)
        {
            if (string.IsNullOrEmpty(value)) throw new ArgumentException("sceneType 不能为空");
        }

        private static RoomProtocol ParseProtocol(string? outerProtocol, uint sceneId)
        {
            switch (outerProtocol)
            {
                case "TCP": return RoomProtocol.Tcp;
                case "KCP": return RoomProtocol.Kcp;
                case "WebSocket": return RoomProtocol.WebSocket;
                default: throw new ArgumentException("不支持的 outer.protocol: " + outerProtocol + " (sceneId=" + sceneId + ")");
            }
        }
    }
}

namespace RoomKit.Fantasy
{
    /// <summary>Game Scene 销毁时兜底停掉巡检定时器（约定 Game Scene type 为 "Game"；自定义 type 可手动调用 Shutdown）。</summary>
    [Entity("Game")]
    public sealed class FantasyRoomDirectoryDestroySystem : DestroySystem<FantasyRoomDirectory>
    {
        protected override void Destroy(FantasyRoomDirectory self)
        {
            self.Shutdown();
        }
    }
}
