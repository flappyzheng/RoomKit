using System;
using System.Collections.Generic;
using Fantasy;
using Fantasy.Entitas;
using Fantasy.Exceptions;
using Fantasy.Network;
using Fantasy.Tasks;

namespace RoomKit.Fantasy
{
    /// <summary>
    /// Room Scene 上的房间宿主（Scene 组件，Entity）：
    /// - 管理本 Scene 里 1..N 个房间的 <see cref="RoomRuntime"/>；
    /// - 用 Scene 定时器驱动所有房间 Tick（定时器回调在 Scene 线程上执行）；
    /// - 处理进房验票（C2R_JoinRoomRequest）、帧转发（C2R_RoomFrame）、内网开局/关闭（G2R_*）；
    /// - 房间结束时下发 R2C_RoomClosed，并向 Game Scene 回推 R2G_RoomClosedRequest 回收槽位。
    ///
    /// 业务接入方式（写在游戏的 SceneLifecycle 里，RoomKit 不自动注册 SceneLifecycle 以免冲突）：
    /// <code>
    /// [Collectible("Room")]
    /// public sealed class MyRoomSceneLifecycle : SceneLifecycle
    /// {
    ///     protected override async FTask OnCreate(Scene scene)
    ///     {
    ///         var host = scene.GetOrAddComponent&lt;FantasyRoomHost&gt;();
    ///         host.Initialize(scene, myFactory, new RoomTicketCodec(secret), maxRooms: 1);
    ///         await FTask.CompletedTask;
    ///     }
    ///
    ///     protected override async FTask OnDestroy(Scene scene)
    ///     {
    ///         scene.GetComponent&lt;FantasyRoomHost&gt;()?.Shutdown();
    ///         await FTask.CompletedTask;
    ///     }
    /// }
    /// </code>
    /// </summary>
    public sealed class FantasyRoomHost : Entity
    {
        private sealed class Participant
        {
            public long PlayerId;
            public int Seat;
            public int ConnId;
        }

        private sealed class RoomInstance
        {
            public RoomRuntime Runtime = null!;
            public readonly Dictionary<int, Session> Sessions = new Dictionary<int, Session>();
            public readonly Dictionary<int, Participant> ByConn = new Dictionary<int, Participant>();
            public readonly Dictionary<long, Participant> ByPlayer = new Dictionary<long, Participant>();
            public long LastTickMs;
            public int FromSceneId;
        }

        private readonly Dictionary<string, RoomInstance> _rooms = new Dictionary<string, RoomInstance>(StringComparer.Ordinal);
        private readonly List<RoomInstance> _instances = new List<RoomInstance>();
        private readonly List<RoomInstance> _tickSnapshot = new List<RoomInstance>();

        private Scene _scene = null!;
        private IRoomGameFactory _factory = null!;
        private RoomTicketCodec _tickets = null!;
        private long _timerId;
        private long _heartbeatTimerId;
        private int _heartbeatIntervalMs = 3000;
        private RoomSyncMode _syncMode = RoomSyncMode.StateSync;
        private string _gameSceneType = "Game";
        private string _version = string.Empty;
        private bool _heartbeatWarningLogged;
        private bool _initialized;
        private bool _draining;

        /// <summary>本 Scene 最多同时承载的房间数。状态同步（一 Scene 一局）建议设 1；帧同步（一 Scene 多局）按压测设上限。</summary>
        public int MaxRooms { get; set; } = int.MaxValue;

        /// <summary>是否已进入优雅排空（心跳上报容量 0，不再接新局，在途房间继续运行）。</summary>
        public bool IsDraining => _draining;

        /// <summary>房间结束通知后延迟多久关闭客户端 Session（毫秒），默认 1000，让 R2C_RoomClosed 有机会送达。</summary>
        public int CloseSessionDelayMs { get; set; } = 1000;

        public bool IsInitialized => _initialized;

        public int ActiveRoomCount => _rooms.Count;

        public event Action<FantasyRoomHost, RoomRuntime, RoomStartInfo>? RoomStarted;

        public event Action<FantasyRoomHost, RoomRuntime, RoomEndInfo>? RoomEnded;

        /// <param name="scene">所属 Room Scene。</param>
        /// <param name="factory">业务房间工厂（创建 IRoomGame 并在 OnRoomStarted 里注册 NetSync 对象）。</param>
        /// <param name="tickets">与 Game Scene 共享密钥的票据编解码器。</param>
        /// <param name="maxRooms">本 Scene 最多同时承载的房间数。</param>
        /// <param name="tickGranularityMs">Tick 定时器粒度（毫秒）；实际 delta 按真实经过时间计算。</param>
        /// <param name="syncMode">本 Scene 上报给 Game 的同步模式（见 README 约定：状态同步一 Scene 一局，帧同步一 Scene 多局）。</param>
        /// <param name="gameSceneType">Game Scene 的 Scene type，用于启动注册与心跳续约，默认 "Game"。</param>
        /// <param name="heartbeatIntervalMs">心跳间隔（毫秒），默认 3000；Game 默认租约 10 秒，断线 15 秒内自动摘除。</param>
        /// <param name="version">随心跳上报的业务版本号/构建串（用于诊断与观测）。</param>
        public void Initialize(Scene scene, IRoomGameFactory factory, RoomTicketCodec tickets, int maxRooms = 1, int tickGranularityMs = 10,
            RoomSyncMode syncMode = RoomSyncMode.StateSync, string gameSceneType = "Game", int heartbeatIntervalMs = 3000, string version = "")
        {
            if (_initialized) throw new InvalidOperationException("FantasyRoomHost 已经初始化");
            if (scene == null) throw new ArgumentNullException(nameof(scene));
            if (factory == null) throw new ArgumentNullException(nameof(factory));
            if (tickets == null) throw new ArgumentNullException(nameof(tickets));
            if (maxRooms <= 0 || maxRooms > 4096) throw new ArgumentOutOfRangeException(nameof(maxRooms));
            if (tickGranularityMs <= 0) throw new ArgumentOutOfRangeException(nameof(tickGranularityMs));
            if (heartbeatIntervalMs <= 0) throw new ArgumentOutOfRangeException(nameof(heartbeatIntervalMs));

            _scene = scene;
            _factory = factory;
            _tickets = tickets;
            MaxRooms = maxRooms;
            _syncMode = syncMode;
            _gameSceneType = string.IsNullOrEmpty(gameSceneType) ? "Game" : gameSceneType;
            _heartbeatIntervalMs = heartbeatIntervalMs;
            _version = version ?? string.Empty;
            _timerId = scene.TimerScheduler.RepeatedTimer(tickGranularityMs, Tick);
            _heartbeatTimerId = scene.TimerScheduler.RepeatedTimer(heartbeatIntervalMs, SendHeartbeat);
            _initialized = true;
            SendHeartbeat();
        }

        /// <summary>
        /// 进入优雅排空：立即心跳上报容量 0（Game 摘除槽位、不再分配新局），在途房间继续运行，
        /// 等 ActiveRoomCount 归零后由宿主退出（配合 Shutdown 关停）。
        /// </summary>
        public void BeginDrain()
        {
            if (!_initialized || _draining) return;
            _draining = true;
            Log.Info($"[RoomKit] Room Scene 进入排空 scene={_scene?.SceneConfigId} activeRooms={_rooms.Count}");
            SendHeartbeat();
        }

        /// <summary>停掉定时器并结束所有房间（SceneLifecycle.OnDestroy / Scene 销毁时调用，可重复调用）。</summary>
        public void Shutdown()
        {
            if (!_initialized) return;
            _initialized = false;

            if (_scene != null && _timerId != 0)
            {
                var timerId = _timerId;
                _scene.TimerScheduler.Remove(ref timerId);
                _timerId = 0;
            }

            if (_scene != null && _heartbeatTimerId != 0)
            {
                var heartbeatTimerId = _heartbeatTimerId;
                _scene.TimerScheduler.Remove(ref heartbeatTimerId);
                _heartbeatTimerId = 0;
            }

            if (_instances.Count == 0) return;

            var snapshot = new List<RoomInstance>(_instances);
            for (var i = 0; i < snapshot.Count; i++)
            {
                try
                {
                    snapshot[i].Runtime.End(RoomEndReason.ClosedByServer);
                }
                catch (Exception e)
                {
                    Log.Warning("[RoomKit] 关闭房间异常 room=" + snapshot[i].Runtime.Info.RoomId + ": " + e.Message);
                }
            }

            _rooms.Clear();
            _instances.Clear();
        }

        // ---------------- 容量上报 / 心跳 ----------------

        private void SendHeartbeat()
        {
            if (!_initialized || _scene == null || _scene.IsDisposed) return;
            SendHeartbeatAsync().Coroutine();
        }

        private async FTask SendHeartbeatAsync()
        {
            try
            {
                var gameScenes = Config.Server.GetSceneBySceneType(_gameSceneType);

                if (gameScenes == null || gameScenes.Count == 0)
                {
                    if (!_heartbeatWarningLogged)
                    {
                        _heartbeatWarningLogged = true;
                        Log.Warning($"[RoomKit] 未找到 Game Scene（type={_gameSceneType}），Room Scene 心跳未启动 scene={_scene.SceneConfigId}");
                    }

                    return;
                }

                for (var i = 0; i < gameScenes.Count; i++)
                {
                    var gameScene = gameScenes[i];
                    if (gameScene == null || gameScene.Id == _scene.SceneConfigId) continue;

                    try
                    {
                        var request = new R2G_RoomSceneHeartbeatRequest
                        {
                            SceneId = _scene.SceneConfigId,
                            SceneType = _scene.SceneType,
                            SyncMode = (int)_syncMode,
                            // 排空时上报容量 0：Game 侧摘除槽位，不再分配新局；在途房间继续跑完
                            Capacity = _draining ? 0 : MaxRooms,
                            ActiveRooms = _rooms.Count,
                            Version = _version,
                        };
                        var result = await _scene.PeerMessenger.Call(gameScene.PeerId, request);
                        var code = result.ErrorCode;
                        if (result is IDisposable disposable) disposable.Dispose();

                        if (code != 0 && code != RoomErrorCode.RoomUnavailable)
                        {
                            Log.Warning($"[RoomKit] Room Scene 心跳被拒绝 scene={_scene.SceneConfigId} game={gameScene.Id} code={code}");
                        }
                    }
                    catch (Exception e)
                    {
                        Log.Warning($"[RoomKit] Room Scene 心跳失败 scene={_scene.SceneConfigId} game={gameScene.Id}: {e.Message}");
                    }
                }
            }
            catch (Exception e)
            {
                Log.Warning($"[RoomKit] Room Scene 心跳异常 scene={_scene.SceneConfigId}: {e.Message}");
            }
        }

        // ---------------- 内网：Game → Room ----------------

        /// <summary>G2R_CreateRoomRequest：开一局房间。返回 RoomErrorCode。</summary>
        public uint StartRoom(
            string roomId,
            RoomSyncMode syncMode,
            int tickMs,
            long seed,
            byte[]? startPayload,
            int maxPlayers,
            IReadOnlyList<long>? playerIds,
            int fromSceneId)
        {
            if (!_initialized) return RoomErrorCode.RoomUnavailable;
            if (_draining) return RoomErrorCode.RoomUnavailable;
            if (string.IsNullOrEmpty(roomId)) return RoomErrorCode.InvalidRequest;
            if (_rooms.ContainsKey(roomId)) return RoomErrorCode.RoomAlreadyExists;
            if (_rooms.Count >= MaxRooms) return RoomErrorCode.RoomFull;
            if (tickMs <= 0) tickMs = 50;

            var info = new RoomStartInfo
            {
                RoomId = roomId,
                SyncMode = syncMode,
                TickMs = tickMs,
                Seed = seed,
                MaxPlayers = maxPlayers > 0 ? maxPlayers : (playerIds?.Count ?? 0),
                PlayerIds = CopyPlayers(playerIds),
                StartPayload = startPayload != null ? (byte[])startPayload.Clone() : null,
                SceneType = _scene.SceneType,
                SceneId = _scene.SceneConfigId,
            };

            RoomRuntime runtime;
            try
            {
                runtime = new RoomRuntime(info);
            }
            catch (Exception e)
            {
                Log.Error("[RoomKit] 创建 RoomRuntime 失败 room=" + roomId + ": " + e.Message);
                return RoomErrorCode.InvalidRequest;
            }

            // 连接关闭交给宿主：先发 R2C_RoomClosed，再延迟 Dispose Session
            runtime.Transport.CloseChannelsOnStop = false;

            var instance = new RoomInstance
            {
                Runtime = runtime,
                LastTickMs = Environment.TickCount64,
                FromSceneId = fromSceneId,
            };
            runtime.Ended += (_, end) => HandleRuntimeEnded(instance, end);

            _rooms[roomId] = instance;
            _instances.Add(instance);

            try
            {
                runtime.Start(_factory);
            }
            catch (Exception e)
            {
                Log.Error("[RoomKit] 房间开局失败 room=" + roomId + ": " + e);
                _rooms.Remove(roomId);
                _instances.Remove(instance);
                try
                {
                    runtime.End(RoomEndReason.Fault);
                }
                catch (Exception)
                {
                    // ignore
                }

                return RoomErrorCode.RoomUnavailable;
            }

            Log.Info($"[RoomKit] 房间已开局 scene={_scene.SceneConfigId} room={roomId} mode={syncMode} tick={tickMs}ms players={info.PlayerIds.Count}");
            RoomStarted?.Invoke(this, runtime, info);
            return RoomErrorCode.Success;
        }

        /// <summary>G2R_CloseRoomRequest：强制关闭指定房间。</summary>
        public uint CloseRoom(string roomId, RoomEndReason reason)
        {
            if (!_initialized) return RoomErrorCode.RoomUnavailable;
            if (string.IsNullOrEmpty(roomId)) return RoomErrorCode.InvalidRequest;
            if (!_rooms.TryGetValue(roomId, out var instance)) return RoomErrorCode.RoomNotFound;

            instance.Runtime.End(reason);
            return RoomErrorCode.Success;
        }

        // ---------------- 外网：客户端进房 / 帧 / 断线 ----------------

        /// <summary>
        /// C2R_JoinRoomRequest：验票并把这条 Session 附着到对应房间的 NetSync 连接上。
        /// 返回 RoomErrorCode；成功时 tickMs 为房间推荐的 tick 间隔。
        /// 连接事件（ClientConnected）在下一次 Tick/Poll 才派发，所以 R2C_RoomFrame 不会早于 Join 响应。
        /// </summary>
        public uint Join(Session session, string? ticket, out int tickMs)
        {
            tickMs = 0;
            if (!_initialized) return RoomErrorCode.RoomUnavailable;
            if (session == null || session.IsDisposed) return RoomErrorCode.InvalidRequest;
            if (!ReferenceEquals(session.Scene, _scene)) return RoomErrorCode.InvalidRequest;
            if (session.GetComponent<RoomSessionComponent>() != null) return RoomErrorCode.AlreadyJoined;

            if (!_tickets.TryValidate(ticket, out var claims, out var ticketError))
            {
                return ticketError == RoomTicketError.Expired ? RoomErrorCode.TicketExpired : RoomErrorCode.InvalidTicket;
            }

            if (!string.Equals(claims.SceneType, _scene.SceneType, StringComparison.Ordinal)
                || claims.SceneId != _scene.SceneConfigId)
            {
                return RoomErrorCode.SceneMismatch;
            }

            if (!_rooms.TryGetValue(claims.RoomId, out var instance))
            {
                return RoomErrorCode.RoomNotFound;
            }

            var runtime = instance.Runtime;
            if (!runtime.IsRunning || runtime.IsEnded || runtime.Info.SyncMode != claims.SyncMode)
            {
                return RoomErrorCode.RoomNotFound;
            }

            // 同一玩家再次带同票据加入 = 断线重连：摘掉旧连接、换绑新连接，不重复占位
            var oldConnId = 0;
            if (instance.ByPlayer.TryGetValue(claims.PlayerId, out var existing))
            {
                oldConnId = existing.ConnId;
                if (instance.Sessions.TryGetValue(oldConnId, out var oldSession))
                {
                    instance.Sessions.Remove(oldConnId);
                    try
                    {
                        if (!oldSession.IsDisposed) oldSession.Dispose();
                    }
                    catch (Exception)
                    {
                        // 旧连接关闭失败不影响新连接接管
                    }
                }

                instance.ByConn.Remove(oldConnId);
                instance.ByPlayer.Remove(claims.PlayerId);
                try
                {
                    runtime.DetachClient(oldConnId);
                }
                catch (Exception)
                {
                    // ignore
                }
            }
            else if (runtime.Info.MaxPlayers > 0 && instance.ByPlayer.Count >= runtime.Info.MaxPlayers)
            {
                return RoomErrorCode.RoomFull;
            }

            int connId = 0;
            try
            {
                connId = runtime.AttachClient(new FantasyRoomSessionChannel(session), claims.PlayerId);
                var component = session.AddComponent<RoomSessionComponent>();
                component.RoomId = claims.RoomId;
                component.ConnId = connId;
                component.PlayerId = claims.PlayerId;
                instance.Sessions[connId] = session;
                var participant = new Participant { PlayerId = claims.PlayerId, Seat = claims.Seat, ConnId = connId };
                instance.ByConn[connId] = participant;
                instance.ByPlayer[claims.PlayerId] = participant;
            }
            catch (Exception e)
            {
                if (connId > 0)
                {
                    instance.ByConn.Remove(connId);
                    instance.Sessions.Remove(connId);
                }

                if (instance.ByPlayer.TryGetValue(claims.PlayerId, out var added) && added.ConnId == connId)
                {
                    instance.ByPlayer.Remove(claims.PlayerId);
                }

                Log.Error("[RoomKit] 附着连接失败 room=" + claims.RoomId + ": " + e.Message);
                return RoomErrorCode.RoomUnavailable;
            }

            tickMs = runtime.Info.TickMs;
            NotifyPlayerJoined(instance, claims.PlayerId, claims.Seat, connId, oldConnId);
            return RoomErrorCode.Success;
        }

        private void NotifyPlayerJoined(RoomInstance instance, long playerId, int seat, int connId, int oldConnId)
        {
            if (instance.Runtime.Game is not IRoomGameSession hooks) return;
            try
            {
                if (oldConnId > 0)
                {
                    hooks.OnPlayerReconnected(instance.Runtime, oldConnId, connId, playerId, seat);
                }
                else
                {
                    hooks.OnPlayerJoined(instance.Runtime, connId, playerId, seat);
                }
            }
            catch (Exception e)
            {
                Log.Error("[RoomKit] 玩家入房回调异常 room=" + instance.Runtime.Info.RoomId + ": " + e.Message);
            }
        }

        /// <summary>C2R_RoomFrame：收到客户端一条 NetSync 帧（入队，下一次 Tick 派发）。</summary>
        public void HandleFrame(Session session, byte[]? payload)
        {
            if (!_initialized || session == null || payload == null || payload.Length == 0) return;
            var component = session.GetComponent<RoomSessionComponent>();
            if (component == null || string.IsNullOrEmpty(component.RoomId)) return;
            if (!_rooms.TryGetValue(component.RoomId, out var instance)) return;
            instance.Runtime.Receive(component.ConnId, payload);
        }

        /// <summary>由 RoomSessionComponentDestroySystem 调用：连接断开。</summary>
        internal void HandleSessionClosed(string roomId, int connId, long playerId)
        {
            if (string.IsNullOrEmpty(roomId)) return;
            if (!_rooms.TryGetValue(roomId, out var instance)) return;

            // 重连时旧连接已从映射里摘掉：它的 DestroySystem 晚到时不应对新连接重复摘除
            if (!instance.ByConn.TryGetValue(connId, out var participant)) return;

            instance.ByConn.Remove(connId);
            instance.Sessions.Remove(connId);
            if (instance.ByPlayer.TryGetValue(participant.PlayerId, out var current) && current.ConnId == connId)
            {
                instance.ByPlayer.Remove(participant.PlayerId);
            }

            instance.Runtime.DetachClient(connId);

            if (instance.Runtime.Game is IRoomGameSession hooks)
            {
                try
                {
                    hooks.OnPlayerLeft(instance.Runtime, connId, participant.PlayerId);
                }
                catch (Exception e)
                {
                    Log.Error("[RoomKit] 玩家离房回调异常 room=" + roomId + ": " + e.Message);
                }
            }
        }

        // ---------------- Tick ----------------

        private void Tick()
        {
            if (!_initialized || _instances.Count == 0) return;

            _tickSnapshot.Clear();
            _tickSnapshot.AddRange(_instances);

            var now = Environment.TickCount64;
            for (var i = 0; i < _tickSnapshot.Count; i++)
            {
                var instance = _tickSnapshot[i];
                var runtime = instance.Runtime;
                if (!runtime.IsRunning || runtime.IsEnded) continue;

                var deltaMs = now - instance.LastTickMs;
                instance.LastTickMs = now;
                if (deltaMs < 0) deltaMs = 0;
                if (deltaMs > 250) deltaMs = 250;

                try
                {
                    runtime.Tick(deltaMs / 1000.0);
                }
                catch (Exception e)
                {
                    Log.Error("[RoomKit] 房间 Tick 异常 room=" + runtime.Info.RoomId + ": " + e);
                    try
                    {
                        runtime.End(RoomEndReason.Fault);
                    }
                    catch (Exception endError)
                    {
                        Log.Error("[RoomKit] 房间异常收尾失败 room=" + runtime.Info.RoomId + ": " + endError.Message);
                    }
                }
            }
        }

        // ---------------- 房间结束收尾 ----------------

        private void HandleRuntimeEnded(RoomInstance instance, RoomEndInfo end)
        {
            var roomId = end.RoomId;
            _rooms.Remove(roomId);
            _instances.Remove(instance);

            var sessions = new List<Session>(instance.Sessions.Values);
            instance.Sessions.Clear();
            instance.ByConn.Clear();
            instance.ByPlayer.Clear();

            for (var i = 0; i < sessions.Count; i++)
            {
                try
                {
                    var session = sessions[i];
                    if (session.IsDisposed) continue;
                    var message = R2C_RoomClosed.Create();
                    message.Reason = (int)end.Reason;
                    session.Send(message);
                }
                catch (Exception e)
                {
                    Log.Warning("[RoomKit] 下发 R2C_RoomClosed 失败: " + e.Message);
                }
            }

            if (sessions.Count > 0 && _scene != null && !_scene.IsDisposed)
            {
                var delay = CloseSessionDelayMs > 0 ? CloseSessionDelayMs : 1000;
                _scene.TimerScheduler.OnceTimer(delay, () =>
                {
                    for (var i = 0; i < sessions.Count; i++)
                    {
                        try
                        {
                            if (!sessions[i].IsDisposed) sessions[i].Dispose();
                        }
                        catch (Exception)
                        {
                            // ignore
                        }
                    }
                });
            }

            if (instance.FromSceneId > 0 && _scene != null)
            {
                if (Config.Server.TryGetScene((uint)instance.FromSceneId, out var gameSceneConfig))
                {
                    NotifyGameRoomClosedAsync(gameSceneConfig.PeerId, end).Coroutine();
                }
            }

            Log.Info($"[RoomKit] 房间结束 scene={_scene?.SceneConfigId} room={roomId} reason={end.Reason}");
            RoomEnded?.Invoke(this, instance.Runtime, end);
        }

        private async FTask NotifyGameRoomClosedAsync(UInt128 gamePeerId, RoomEndInfo end)
        {
            try
            {
                var request = new R2G_RoomClosedRequest
                {
                    RoomId = end.RoomId,
                    Reason = (int)end.Reason,
                    ResultPayload = end.ResultPayload,
                };
                var result = await _scene.PeerMessenger.Call(gamePeerId, request);
                if (result.ErrorCode != 0)
                {
                    Log.Warning($"[RoomKit] 通知 Game 房间结束返回错误 room={end.RoomId} code={result.ErrorCode}");
                }

                if (result is IDisposable disposable) disposable.Dispose();
            }
            catch (PeerDisconnectedException e)
            {
                Log.Warning($"[RoomKit] 通知 Game 房间结束失败（Game 已断开）room={end.RoomId}: {e.Message}");
            }
            catch (TimeoutException e)
            {
                Log.Warning($"[RoomKit] 通知 Game 房间结束超时 room={end.RoomId}: {e.Message}");
            }
            catch (Exception e)
            {
                Log.Warning($"[RoomKit] 通知 Game 房间结束异常 room={end.RoomId}: {e.Message}");
            }
        }

        private static IReadOnlyList<long> CopyPlayers(IReadOnlyList<long>? source)
        {
            if (source == null || source.Count == 0) return Array.Empty<long>();
            var copy = new long[source.Count];
            for (var i = 0; i < source.Count; i++) copy[i] = source[i];
            return copy;
        }
    }

    /// <summary>Scene 销毁时兜底关停宿主（与 SceneLifecycle.OnDestroy 里的 Shutdown 幂等）。</summary>
    [Entity("Room")]
    public sealed class FantasyRoomHostDestroySystem : DestroySystem<FantasyRoomHost>
    {
        protected override void Destroy(FantasyRoomHost self)
        {
            self.Shutdown();
        }
    }
}
