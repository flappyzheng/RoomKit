#nullable enable
using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace RoomKit
{
    /// <summary>票据里携带的断言。Game 签发，Room Scene 本地验签后使用。</summary>
    public sealed class RoomTicketClaims
    {
        /// <summary>房间 Id（由 Game 分配，单次对局唯一）。</summary>
        public string RoomId { get; set; } = string.Empty;

        /// <summary>玩家 Id（业务自己的身份 Id，仅用于入房校验/重复检测）。</summary>
        public long PlayerId { get; set; }

        /// <summary>座位号（0 起，由 Game 分配）。</summary>
        public int Seat { get; set; }

        /// <summary>签发目标的 Scene type（约定为 "Room"）。</summary>
        public string SceneType { get; set; } = string.Empty;

        /// <summary>签发目标的 SceneConfigId，防止票据被拿到别的 Room Scene 用。</summary>
        public uint SceneId { get; set; }

        /// <summary>同步模式（0 状态同步 / 1 帧同步）。</summary>
        public RoomSyncMode SyncMode { get; set; }

        /// <summary>过期时间（Unix 毫秒，UTC）。</summary>
        public long ExpireAtUnixMs { get; set; }

        public RoomTicketClaims Clone()
        {
            return new RoomTicketClaims
            {
                RoomId = RoomId,
                PlayerId = PlayerId,
                Seat = Seat,
                SceneType = SceneType,
                SceneId = SceneId,
                SyncMode = SyncMode,
                ExpireAtUnixMs = ExpireAtUnixMs,
            };
        }
    }

    public enum RoomTicketError
    {
        None = 0,
        Malformed = 1,
        UnsupportedVersion = 2,
        BadSignature = 3,
        Expired = 4,
    }

    /// <summary>
    /// 房间票据编解码：HMAC-SHA256 签名，格式 <c>rk1.&lt;base64url(payload)&gt;.&lt;base64url(sig)&gt;</c>。
    /// Game 和 Room Scene 共享同一密钥，Room Scene 本地验签，不需要回问 Game。
    /// 纯 C#（netstandard2.1），Unity / .NET 两端通用。
    /// </summary>
    public sealed class RoomTicketCodec
    {
        public const string TokenPrefix = "rk1";

        private const byte PayloadVersion = 1;
        private const int MaxTokenLength = 4096;

        private readonly byte[] _secret;
        private readonly Func<long> _utcNowMs;

        /// <param name="secret">共享密钥（非空），两端必须一致。</param>
        /// <param name="utcNowMs">时钟（Unix 毫秒），测试可注入；默认取系统 UTC 时间。</param>
        public RoomTicketCodec(string secret, Func<long>? utcNowMs = null)
        {
            if (string.IsNullOrEmpty(secret)) throw new ArgumentException("secret 不能为空", nameof(secret));
            _secret = Encoding.UTF8.GetBytes(secret);
            _utcNowMs = utcNowMs ?? (() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        }

        /// <summary>
        /// 签发一张票据。<paramref name="ttlMs"/> 只在 claims.ExpireAtUnixMs &lt;= 0 时生效。
        /// </summary>
        public string Issue(RoomTicketClaims claims, long ttlMs = 300_000)
        {
            if (claims == null) throw new ArgumentNullException(nameof(claims));
            var copy = claims.Clone();
            if (string.IsNullOrEmpty(copy.RoomId)) throw new ArgumentException("RoomId 不能为空", nameof(claims));
            if (copy.ExpireAtUnixMs <= 0)
            {
                if (ttlMs <= 0) throw new ArgumentOutOfRangeException(nameof(ttlMs), "ttlMs 必须大于 0");
                copy.ExpireAtUnixMs = _utcNowMs() + ttlMs;
            }

            var payload = EncodeClaims(copy);
            var signature = Sign(payload);
            return TokenPrefix + "." + Base64UrlEncode(payload) + "." + Base64UrlEncode(signature);
        }

        /// <summary>校验票据签名与过期时间。失败时 <paramref name="claims"/> 为 null。</summary>
        public bool TryValidate(string? token, out RoomTicketClaims claims, out RoomTicketError error)
        {
            claims = null!;
            error = RoomTicketError.Malformed;

            if (string.IsNullOrEmpty(token) || token!.Length > MaxTokenLength) return false;

            var firstDot = token.IndexOf('.');
            if (firstDot <= 0) return false;
            var secondDot = token.IndexOf('.', firstDot + 1);
            if (secondDot <= firstDot + 1 || secondDot >= token.Length - 1) return false;
            // 不允许额外的 '.'，避免歧义
            if (token.IndexOf('.', secondDot + 1) >= 0) return false;

            var prefix = token.Substring(0, firstDot);
            if (prefix != TokenPrefix)
            {
                error = RoomTicketError.UnsupportedVersion;
                return false;
            }

            byte[] payload;
            byte[] signature;
            try
            {
                payload = Base64UrlDecode(token.Substring(firstDot + 1, secondDot - firstDot - 1));
                signature = Base64UrlDecode(token.Substring(secondDot + 1));
            }
            catch (FormatException)
            {
                error = RoomTicketError.Malformed;
                return false;
            }

            var expected = Sign(payload);
            if (signature.Length != expected.Length || !FixedTimeEquals(signature, expected))
            {
                error = RoomTicketError.BadSignature;
                return false;
            }

            if (!TryDecodeClaims(payload, out var decoded, out error)) return false;

            if (decoded.ExpireAtUnixMs <= _utcNowMs())
            {
                error = RoomTicketError.Expired;
                return false;
            }

            claims = decoded;
            error = RoomTicketError.None;
            return true;
        }

        private static bool FixedTimeEquals(byte[] a, byte[] b)
        {
            var diff = 0;
            for (var i = 0; i < a.Length; i++) diff |= a[i] ^ b[i];
            return diff == 0;
        }

        private byte[] Sign(byte[] payload)
        {
            using (var hmac = new HMACSHA256(_secret))
            {
                return hmac.ComputeHash(payload);
            }
        }

        private static byte[] EncodeClaims(RoomTicketClaims claims)
        {
            using (var stream = new MemoryStream(64))
            using (var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true))
            {
                writer.Write(PayloadVersion);
                writer.Write(claims.RoomId ?? string.Empty);
                writer.Write(claims.PlayerId);
                writer.Write(claims.Seat);
                writer.Write(claims.SceneType ?? string.Empty);
                writer.Write(claims.SceneId);
                writer.Write((byte)claims.SyncMode);
                writer.Write(claims.ExpireAtUnixMs);
                writer.Flush();
                return stream.ToArray();
            }
        }

        private static bool TryDecodeClaims(byte[] payload, out RoomTicketClaims claims, out RoomTicketError error)
        {
            claims = null!;
            error = RoomTicketError.Malformed;

            try
            {
                using (var stream = new MemoryStream(payload, writable: false))
                using (var reader = new BinaryReader(stream, Encoding.UTF8, leaveOpen: true))
                {
                    var version = reader.ReadByte();
                    if (version != PayloadVersion)
                    {
                        error = RoomTicketError.UnsupportedVersion;
                        return false;
                    }

                    var roomId = reader.ReadString();
                    var playerId = reader.ReadInt64();
                    var seat = reader.ReadInt32();
                    var sceneType = reader.ReadString();
                    var sceneId = reader.ReadUInt32();
                    var syncMode = (RoomSyncMode)reader.ReadByte();
                    var expireAt = reader.ReadInt64();

                    if (roomId.Length == 0 || expireAt <= 0)
                    {
                        error = RoomTicketError.Malformed;
                        return false;
                    }

                    claims = new RoomTicketClaims
                    {
                        RoomId = roomId,
                        PlayerId = playerId,
                        Seat = seat,
                        SceneType = sceneType,
                        SceneId = sceneId,
                        SyncMode = syncMode,
                        ExpireAtUnixMs = expireAt,
                    };
                    error = RoomTicketError.None;
                    return true;
                }
            }
            catch (Exception)
            {
                error = RoomTicketError.Malformed;
                return false;
            }
        }

        private static string Base64UrlEncode(byte[] bytes)
        {
            return Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        }

        private static byte[] Base64UrlDecode(string text)
        {
            var padded = text.Replace('-', '+').Replace('_', '/');
            switch (padded.Length % 4)
            {
                case 2: padded += "=="; break;
                case 3: padded += "="; break;
                case 1: throw new FormatException("非法 base64url 长度");
            }
            return Convert.FromBase64String(padded);
        }
    }
}
