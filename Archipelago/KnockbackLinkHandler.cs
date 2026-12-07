using System;
using System.Collections.Generic;
using System.Linq;
using Archipelago.MultiClient.Net;
using Archipelago.MultiClient.Net.Packets;
using LaMulana2Archipelago.Managers;
using Newtonsoft.Json.Linq;

namespace LaMulana2Archipelago.Archipelago
{
    /// <summary>
    /// KnockbackLink: the community link (PixelDraw, Silksong, PEAK, Noita, …) where
    /// taking a knockback sends the other linked players flying, without damage.
    ///
    /// Wire format (Bounce, tag "KnockbackLink"):
    ///   source  slot name            uuid   client uuid (lets two clients on the
    ///   cause   free text                    same slot link to each other)
    ///   time    unix seconds (double) value  {x, y, z} velocity CHANGE, floats:
    ///                                         +x right, +y up, z unused in 2D
    /// Scale convention: a standard enemy hit is ~40 (PixelDraw / Silksong).
    ///
    /// Sending: <see cref="TrapManager"/> watches the player entering the DMG state
    /// (any hit knockback: enemies, spikes, projectiles, our traps, a full-speed
    /// Gale Fibula wall bonk) and calls <see cref="ReportKnockback"/>.
    /// Receiving: queued here on the socket thread, drained by TrapManager on the
    /// main thread into a regular-strength, no-damage hit.
    /// </summary>
    public class KnockbackLinkHandler
    {
        public const string Tag = "KnockbackLink";

        /// <summary>Same send throttle as PEAK: at most one packet per 2 s.</summary>
        private const float SendCooldownSeconds = 2f;

        private readonly ArchipelagoSession _session;
        private readonly string _slotName;
        private readonly string _uuid;
        private bool _enabled;
        private float _nextSendTime;

        public struct Incoming
        {
            public float X, Y;
            public string Source, Cause;
        }

        private static readonly Queue<Incoming> _incoming = new Queue<Incoming>();
        private static readonly object _lock = new object();

        public bool IsEnabled => _enabled;

        public KnockbackLinkHandler(ArchipelagoSession session, string slotName, bool enabled)
        {
            _session = session;
            _slotName = slotName;
            _uuid = session?.ConnectionInfo?.Uuid;
            if (_session != null)
                _session.Socket.PacketReceived += OnPacket;
            SetEnabled(enabled);
        }

        public void SetEnabled(bool enabled)
        {
            _enabled = enabled;
            try
            {
                var tags = (_session.ConnectionInfo.Tags ?? new string[0]).ToList();
                bool has = tags.Contains(Tag);
                if (enabled && !has) tags.Add(Tag);
                else if (!enabled && has) tags.Remove(Tag);
                else return;
                // Merges with the current tag set, so DeathLink's tag is kept (and
                // DeathLinkService.Enable/Disable keep ours the same way).
                _session.ConnectionInfo.UpdateConnectionOptions(tags.ToArray());
                Plugin.Log.LogInfo($"[KBLINK] KnockbackLink {(enabled ? "enabled" : "disabled")}");
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning("[KBLINK] tag update failed: " + ex.Message);
            }
        }

        public void ToggleEnabled() => SetEnabled(!_enabled);

        /// <summary>Unhook from the session (disconnect / new session).</summary>
        public void Dispose()
        {
            try { if (_session != null) _session.Socket.PacketReceived -= OnPacket; } catch { }
            lock (_lock) _incoming.Clear();
        }

        // ── Receive (socket thread) ──────────────────────────────────────

        private void OnPacket(ArchipelagoPacketBase packet)
        {
            if (!_enabled || !(packet is BouncedPacket bounce)) return;
            if (bounce.Tags == null || !bounce.Tags.Contains(Tag) || bounce.Data == null) return;

            try
            {
                var data = bounce.Data;
                string uuid = Str(data, "uuid");
                string source = Str(data, "source");

                // Own echo. uuid first: a different client on the SAME slot (e.g. the
                // tester script) is a legit linker per the spec. No uuid → by name.
                if (!string.IsNullOrEmpty(uuid))
                {
                    if (uuid == _uuid) return;
                }
                else if (source == _slotName) return;

                // No timestamp filtering on purpose: Silksong's rejected-by-clock-skew
                // bug. Echoes are already caught above.

                float x = 0f, y = 0f;
                if (data.TryGetValue("value", out JToken v) && v is JObject vo)
                {
                    x = vo["x"]?.ToObject<float>() ?? 0f;
                    y = vo["y"]?.ToObject<float>() ?? 0f;
                }
                if (x * x + y * y < 0.01f) return;

                var inc = new Incoming { X = x, Y = y, Source = source, Cause = Str(data, "cause") };
                lock (_lock)
                {
                    // A barrage of links collapses into one pending shove.
                    if (_incoming.Count < 1) _incoming.Enqueue(inc);
                }
                Plugin.Log.LogInfo($"[KBLINK] Received from {source ?? "?"}: x={x:0.##} y={y:0.##}"
                    + (string.IsNullOrEmpty(inc.Cause) ? "" : $" ({inc.Cause})"));
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning("[KBLINK] bad bounce: " + ex.Message);
            }
        }

        private static string Str(Dictionary<string, JToken> d, string key)
            => d.TryGetValue(key, out JToken t) && t != null && t.Type != JTokenType.Null ? t.ToString() : null;

        /// <summary>Main thread: take the next received knockback, if any.</summary>
        public static bool TryDequeue(out Incoming inc)
        {
            lock (_lock)
            {
                if (_incoming.Count > 0) { inc = _incoming.Dequeue(); return true; }
            }
            inc = default(Incoming);
            return false;
        }

        // ── Send (main thread) ───────────────────────────────────────────

        /// <summary>
        /// Broadcast a knockback the player just took. <paramref name="x"/>/<paramref name="y"/>
        /// are already in link units (~40 = a regular enemy hit).
        /// </summary>
        public void ReportKnockback(float x, float y, string cause)
        {
            if (!_enabled || _session == null) return;
            float now = UnityEngine.Time.realtimeSinceStartup;
            if (now < _nextSendTime) return;
            _nextSendTime = now + SendCooldownSeconds;

            try
            {
                var packet = new BouncePacket
                {
                    Tags = new List<string> { Tag },
                    Data = new Dictionary<string, JToken>
                    {
                        { "time", JToken.FromObject((DateTime.UtcNow - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalSeconds) },
                        { "source", JToken.FromObject(_slotName ?? "") },
                        { "uuid", JToken.FromObject(_uuid ?? "") },
                        { "cause", JToken.FromObject(_slotName + " " + (cause ?? "got knocked back")) },
                        { "value", JToken.FromObject(new Dictionary<string, float> { { "x", x }, { "y", y }, { "z", 0f } }) },
                    }
                };
                _session.Socket.SendPacketAsync(packet);
                Plugin.Log.LogInfo($"[KBLINK] Sent: x={x:0.##} y={y:0.##} ({cause})");
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning("[KBLINK] send failed: " + ex.Message);
            }
        }
    }
}
