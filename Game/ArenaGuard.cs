using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using YGOSharp.Network;
using YGOSharp.Network.Enums;
using YGOSharp.OCGWrapper.Enums;

namespace WindBot.Game
{
    /// <summary>
    /// ygo-llm-arena add-on: crash guard, answer gate and watchdog of the brain player (see LlmGameAI). Exists only
    /// with BrainUrl; without it WindBot is the stock bot.
    ///
    /// Every decision goes through here: LlmGameAI opens it with Ask() and answers through Answer(), the only place
    /// that writes a CTOS_RESPONSE. Order for a decision: brain (BrainClient already retries once) -> structural
    /// default. The default is built from the packet's own bytes (re-read, never from ClientCard lookups):
    ///   chain/cancelable -> -1 (decline; forced chain -> 0), idle -> battle if offered else end, battle -> main2 else
    ///   end, select card -> first min indexes, unselect -> finish else first, yes/no/effect/option/announce number
    ///   -> 0, place -> first free zones, position -> first bit, sum -> smallest subset that meets the target,
    ///   counter -> greedy, announce attrib/race -> first count bits, announce card -> a literal code from the
    ///   packet's own filter, else surrender; sort card -> identity, sort chain -> -1, RPS/first-player -> 1.
    /// It is reported as ARENA {"event":"decision",...,"source":"fallback"} plus /events `decision`, and counted
    /// per duel: ArenaRoom puts the count into ARENA duel_end ("fallbacks"), LlmGameAI into /events `duel_end`.
    ///
    /// Arguments (key=value, case-insensitive):
    ///   OnError=fallback|surrender   what a failed decision does (default fallback): the structural default, or
    ///                                CTOS_SURRENDER + ARENA {"event":"surrender","failure":...} for strict stat runs
    ///   ArenaFailAt=n                debug: throw inside the n-th brain decision of this process (n >= 1); must
    ///                                yield exactly one fallback and the duel continues
    ///   ArenaBadAnswerAt=n           debug: send an illegal answer (0x7F bytes) for the n-th brain decision (the
    ///                                next brain decision if that one is SELECT_TP), which exercises the retry path
    ///   ArenaBadCount=k              debug: with ArenaBadAnswerAt, spoil k consecutive answers (default 1); the
    ///                                structural default after the first is spoiled too, so k=2 ends in retry_loop
    ///   ArenaRetryLimit=n            debug: consecutive rejected answers before the retry_loop surrender (default 2)
    ///   BrainTimeout=s               shared with BrainClient (default 180); watchdog limit is this + 30 s
    ///
    /// Watchdog events: ARENA + /events `ask {msg, turn, seq}` when a decision is asked and `answered {ms, source,
    /// seq}` when its CTOS_RESPONSE goes out (not for locally forced answers: they take no time). A timer thread
    /// answers a decision still owed after BrainTimeout + 30 s with the structural default; Answer() and the timer
    /// share one lock, so exactly one of them sends, and the brain's late answer is dropped.
    /// Rejected answer: a real MSG_RETRY: 1st -> the re-sent select is answered with the structural default, 2nd
    /// consecutive -> surrender with failure "retry_loop" (OnError=surrender: the 1st, failure "invalid_answer").
    /// A detected re-send (Multirole's actual behaviour: the same select again, see Ask()) never surrenders: the 1st
    /// re-asks the brain once with retryReason, the next gets the structural default (see OnResend).
    /// The /events `answered` payload is {ms, source, seq, decisionType, optionIds}: the answer actually played.
    /// Non-decision handlers: an exception in a stock handler (GameBehavior hook) is fatal with BrainUrl set:
    /// ARENA {"event":"error","failure":"state_desync",...}, then exit code 4 (the prompt would show a wrong board).
    /// Other exit codes: 0 match finished, 2 join/version/deck error, 3 connection closed early (ArenaRoom).
    /// </summary>
    public class ArenaGuard
    {
        private const int WATCHDOG_EXTRA_S = 30;
        private const long OPCODE_ISCODE = 0x4000010000000000L; // ocgapi_constants.h; only used to find literal codes
        private const long OPCODE_MASK = 0x4000000000000000L;   // every operator has this bit set

        private static int _fallbacks;

        public static bool Active { get; private set; }

        /// <summary>Structural defaults sent in the current duel (read by ArenaRoom for duel_end).</summary>
        public static int Fallbacks { get { return _fallbacks; } }

        private readonly YGOClient _conn;
        private readonly Duel _duel;
        private readonly BrainClient _brain;
        private readonly string _matchId;
        private readonly string _playerId;
        private readonly Func<int> _duelNo;
        private readonly object _lock = new object();
        private readonly bool _surrenderMode;
        private readonly long _watchdogMs;
        private readonly int _failAt;
        private readonly int _badAt;
        private readonly int _badCount;
        private readonly int _retryLimit;
        private readonly Timer _timer;
        private readonly Stopwatch _clock = new Stopwatch();

        private bool _open;          // a decision is owed
        private bool _report;        // ask/answered events for the open decision
        private bool _surrendered;
        private int _seq;
        private string _type;
        private byte[] _raw;
        private string _lastType;
        private int _lastSeq;
        private int _brainCalls;
        private int _badLeft;        // illegal answers still to send (debug ArenaBadAnswerAt)
        private int _traceLeft;
        private byte[] _lastRaw;     // packet of the last brain/fallback-answered decision (resend detection)
        private bool _quiet;         // nothing but hints arrived since that answer
        private int _retryStreak;
        private bool _retryDefaultNext;
        private bool _retryAnswered;
        private int _resendStreak;   // consecutive detected re-sends of the same select
        private int _resendMode;     // what the re-sent select gets (ResendNone/Reask/Default)
        private List<int> _lastIds;  // option ids of the last brain answer actually sent (null otherwise)

        public const int ResendNone = 0;
        public const int ResendReask = 1;   // ask the brain once more (odd re-sends)
        public const int ResendDefault = 2; // structural default (even re-sends)
        private const int RESEND_CAP = 12;  // safety net against an endless loop, not a normal path

        public ArenaGuard(YGOClient conn, Duel duel, BrainClient brain, string matchId, string playerId, Func<int> duelNo)
        {
            _conn = conn;
            _duel = duel;
            _brain = brain;
            _matchId = matchId;
            _playerId = playerId;
            _duelNo = duelNo;
            string onError = Config.GetString("OnError", "fallback").ToLowerInvariant();
            _surrenderMode = onError == "surrender";
            if (!_surrenderMode && onError != "fallback")
                Arena("llm_error", "\"error\":" + ArenaJson.Write("OnError must be fallback or surrender, got " + onError + "; using fallback"));
            _watchdogMs = (Config.GetInt("BrainTimeout", 180) + WATCHDOG_EXTRA_S) * 1000L;
            _failAt = Config.GetInt("ArenaFailAt", 0);
            _badAt = Config.GetInt("ArenaBadAnswerAt", 0);
            _badCount = Math.Max(1, Config.GetInt("ArenaBadCount", 1));
            _retryLimit = Math.Max(2, Config.GetInt("ArenaRetryLimit", 2));
            Active = true;
            _timer = new Timer(delegate(object state) { Watchdog(); }, null, 1000, 1000);
        }

        // ------------------------------------------------------------------------------------------ message table

        /// <summary>decisionType of a decision message (brain/src/decide/decision.types.ts), null for any other.</summary>
        public static string TypeName(GameMessage msg)
        {
            switch (msg)
            {
                case GameMessage.SelectIdleCmd: return "SELECT_IDLECMD";
                case GameMessage.SelectBattleCmd: return "SELECT_BATTLECMD";
                case GameMessage.SelectCard: return "SELECT_CARD";
                case GameMessage.SelectTribute: return "SELECT_TRIBUTE";
                case GameMessage.SelectUnselect: return "SELECT_UNSELECT_CARD";
                case GameMessage.SelectChain: return "SELECT_CHAIN";
                case GameMessage.SelectCounter: return "SELECT_COUNTER";
                case GameMessage.SelectDisfield: return "SELECT_DISFIELD";
                case GameMessage.SelectPlace: return "SELECT_PLACE";
                case GameMessage.SelectEffectYn: return "SELECT_EFFECTYN";
                case GameMessage.SelectYesNo: return "SELECT_YESNO";
                case GameMessage.SelectOption: return "SELECT_OPTION";
                case GameMessage.SelectPosition: return "SELECT_POSITION";
                case GameMessage.SelectSum: return "SELECT_SUM";
                case GameMessage.AnnounceAttrib: return "ANNOUNCE_ATTRIB";
                case GameMessage.AnnounceRace: return "ANNOUNCE_RACE";
                case GameMessage.AnnounceNumber: return "ANNOUNCE_NUMBER";
                case GameMessage.AnnounceCard: return "ANNOUNCE_CARD";
                case GameMessage.SortCard: return "SORT_CARD";
                case GameMessage.SortChain: return "SORT_CHAIN";
                case GameMessage.RockPaperScissors: return "ROCK_PAPER_SCISSORS";
                default: return null;
            }
        }

        // ------------------------------------------------------------------------------------------- ask / answer

        /// <summary>A decision is asked: remember its packet, start the watchdog clock.</summary>
        public void Ask(string type, int seq, byte[] raw, bool report)
        {
            lock (_lock)
            {
                // Multirole 11.0 does not send MSG_RETRY for a rejected answer: it re-sends the same select (after a
                // MSG_HINT). Identical bytes right after a brain/fallback answer, with no state message between, count
                // as a detected re-send (OnResend: not proof of rejection, so never a surrender reason). Locally forced
                // answers are exempt (the chain window repeats with identical bytes).
                bool resent = report && _quiet && _lastRaw != null && SameBytes(raw, _lastRaw) && !_retryDefaultNext;
                if (resent)
                    OnResend();
                else
                {
                    _resendStreak = 0;
                    _resendMode = ResendNone;
                    if (_retryAnswered)
                    {
                        _retryAnswered = false; // the default after a retry was accepted
                        _retryStreak = 0;
                    }
                }
                _quiet = false;
                _open = !_surrendered;
                _type = type;
                _seq = seq;
                _raw = raw;
                _report = report;
                _lastType = type;
                _lastSeq = seq;
                _clock.Reset();
                _clock.Start();
            }
            if (report)
            {
                Arena("ask", "\"duel\":" + _duelNo() + ",\"seq\":" + seq + ",\"msg\":" + ArenaJson.Write(type) + ",\"turn\":" + _duel.Turn);
                Event("ask", D("msg", type, "turn", _duel.Turn, "seq", seq));
            }
        }

        /// <summary>
        /// The only place that sends a CTOS_RESPONSE (or HandResult/TpResult). False when the decision was answered
        /// already (watchdog got there first): the caller must drop its answer.
        /// </summary>
        public bool Answer(CtosMessage reply, byte[] bytes, string source, List<int> optionIds)
        {
            lock (_lock)
            {
                if (!_open)
                    return false;
                if (_badLeft > 0 && reply == CtosMessage.Response && source == "brain")
                    bytes = Spoil(bytes);
                Transmit(reply, bytes);
                Close(source, optionIds);
                return true;
            }
        }

        /// <summary>Option ids of the last brain answer that was sent (null after a fallback or forced answer).</summary>
        public List<int> LastIds
        {
            get { lock (_lock) { return _lastIds == null ? null : new List<int>(_lastIds); } }
        }

        /// <summary>
        /// Answers the open decision with the structural default (or surrenders in OnError=surrender mode).
        /// True when nothing is owed any more.
        /// </summary>
        public bool Fallback(string reason)
        {
            lock (_lock)
            {
                if (!_open)
                    return true;
                if (_surrenderMode)
                {
                    SurrenderLocked("brain_failure", _type + ": " + reason);
                    return true;
                }
                CtosMessage reply;
                byte[] bytes;
                try
                {
                    bytes = StructuralDefault(_raw, _duel.IsFirst, out reply);
                }
                catch (Exception ex)
                {
                    SurrenderLocked("no_default", _type + ": " + ex.Message + " (after: " + reason + ")");
                    return true;
                }
                if (_badLeft > 0 && reply == CtosMessage.Response)
                    bytes = Spoil(bytes); // ArenaBadCount > 1: the default is rejected too
                Transmit(reply, bytes);
                Arena("decision", "\"duel\":" + _duelNo() + ",\"seq\":" + _seq + ",\"type\":" + ArenaJson.Write(_type)
                    + ",\"source\":\"fallback\",\"reason\":" + ArenaJson.Write(reason));
                Event("decision", D("decisionType", _type, "source", "fallback", "seq", _seq, "error", reason));
                Close("fallback", null);
                return true;
            }
        }

        /// <summary>
        /// The answer actually played is reported: /events `answered` carries {seq, source, optionIds, decisionType}
        /// (optionIds absent for a structural default: it is raw bytes, not option ids).
        /// </summary>
        private void Close(string source, List<int> ids)
        {
            long ms = _clock.ElapsedMilliseconds;
            _open = false;
            _quiet = true;
            _lastRaw = _report ? _raw : null;
            _lastIds = source == "brain" && ids != null ? new List<int>(ids) : null;
            if (source == "fallback")
                Interlocked.Increment(ref _fallbacks);
            if (_report)
            {
                Arena("answered", "\"duel\":" + _duelNo() + ",\"seq\":" + _seq + ",\"ms\":" + ms + ",\"source\":" + ArenaJson.Write(source));
                Event("answered", D("ms", ms, "source", source, "seq", _seq, "decisionType", _type, "optionIds", ids));
            }
        }

        private void Transmit(CtosMessage reply, byte[] bytes)
        {
            if (reply == CtosMessage.Response)
            {
                BinaryWriter w = GamePacketFactory.Create(CtosMessage.Response);
                w.Write(bytes);
                _conn.Send(w);
            }
            else
                _conn.Send(reply, bytes[0]);
        }

        /// <summary>Debug hooks: counts brain decisions, throws at ArenaFailAt, arms ArenaBadAnswerAt.</summary>
        public void BeforeBrain()
        {
            int n = Interlocked.Increment(ref _brainCalls);
            if (n == _badAt)
                lock (_lock)
                    _badLeft = _badCount;
            if (n == _failAt)
                throw new InvalidOperationException("ArenaFailAt=" + n + ": injected exception");
        }

        private void Watchdog()
        {
            try
            {
                lock (_lock)
                {
                    if (!_open || _clock.ElapsedMilliseconds < _watchdogMs)
                        return;
                    Arena("watchdog", "\"duel\":" + _duelNo() + ",\"seq\":" + _seq + ",\"type\":" + ArenaJson.Write(_type)
                        + ",\"waitedMs\":" + _clock.ElapsedMilliseconds);
                    Fallback("watchdog: no answer after " + (_watchdogMs / 1000) + " s");
                }
            }
            catch (Exception ex)
            {
                Arena("llm_error", "\"msg\":\"watchdog\",\"error\":" + ArenaJson.Write(ex.GetType().Name + ": " + ex.Message));
            }
        }

        // ------------------------------------------------------------------------------------------ retry / duel

        /// <summary>
        /// Every game message, called before the decision handlers. Anything but a hint, a retry or a decision shows
        /// that the engine accepted the last answer (resend detection, retry streak); a decision is judged in Ask().
        /// </summary>
        public void OnGameMessage(GameMessage msg)
        {
            if (_traceLeft > 0) // debug ArenaBadAnswerAt: what does the engine send after the illegal answer?
            {
                _traceLeft--;
                Arena("after_bad", "\"msg\":" + ArenaJson.Write(msg.ToString()));
            }
            if (msg == GameMessage.Retry || msg == GameMessage.Hint || TypeName(msg) != null)
                return;
            lock (_lock)
            {
                _quiet = false;
                if (_retryAnswered)
                {
                    _retryAnswered = false;
                    _retryStreak = 0;
                }
            }
        }

        /// <summary>
        /// MSG_RETRY itself (called with "msg_retry"): the engine rejected the last answer for sure. 1st -> the re-sent
        /// select gets the structural default, 2nd in a row -> surrender "retry_loop" (OnError=surrender: at once).
        /// </summary>
        public void OnRetry(string via)
        {
            lock (_lock)
            {
                _retryStreak++;
                _retryAnswered = false;
                Event("retry", D("via", via, "lastType", _lastType, "lastSeq", _lastSeq, "streak", _retryStreak));
                if (_surrenderMode)
                    SurrenderLocked("invalid_answer", via + " after " + _lastType);
                else if (_retryStreak >= _retryLimit)
                    SurrenderLocked("retry_loop", via + " twice in a row, last " + _lastType);
                else
                    _retryDefaultNext = true;
            }
        }

        /// <summary>
        /// Detected re-send (identical select bytes right after our answer; caller holds the lock). It may be a rejected
        /// answer or a legitimately repeated window, so it never surrenders on its own: the 1st re-send re-asks the
        /// brain once (LlmGameAI sends retryReason; the same ids again -> structural default), the 2nd gets the
        /// structural default, and so on alternating. RESEND_CAP identical re-sends in a row end the duel as
        /// "resend_loop" so that a protocol bug cannot loop forever.
        /// </summary>
        private void OnResend()
        {
            _resendStreak++;
            Arena("retry", "\"duel\":" + _duelNo() + ",\"via\":\"resend\",\"lastType\":" + ArenaJson.Write(_lastType) + ",\"streak\":" + _resendStreak);
            Event("retry", D("via", "resend", "lastType", _lastType, "lastSeq", _lastSeq, "streak", _resendStreak));
            if (_resendStreak >= RESEND_CAP)
                SurrenderLocked("resend_loop", "select re-sent " + _resendStreak + " times in a row, last " + _lastType);
            else
                _resendMode = _resendStreak % 2 == 1 ? ResendReask : ResendDefault;
        }

        /// <summary>What the just-asked decision gets after a detected re-send (ResendNone/Reask/Default); read once.</summary>
        public int ConsumeResend()
        {
            lock (_lock)
            {
                int mode = _resendMode;
                _resendMode = ResendNone;
                return mode;
            }
        }

        /// <summary>True once after a MSG_RETRY: the next decision (the re-sent select) gets the structural default.</summary>
        public bool ConsumeRetryDefault()
        {
            lock (_lock)
            {
                if (!_retryDefaultNext)
                    return false;
                _retryDefaultNext = false;
                _retryAnswered = true;
                return true;
            }
        }

        /// <summary>Duel finished: reset the per-duel counters (after ArenaRoom printed duel_end).</summary>
        public void EndDuel()
        {
            Interlocked.Exchange(ref _fallbacks, 0);
            lock (_lock)
            {
                _retryStreak = 0;
                _retryDefaultNext = false;
                _retryAnswered = false;
                _resendStreak = 0;
                _resendMode = ResendNone;
                _lastIds = null;
                _surrendered = false;
            }
        }

        // -------------------------------------------------------------------------------------- surrender / fatal

        private void SurrenderLocked(string failure, string reason)
        {
            _open = false;
            if (_surrendered)
                return;
            _surrendered = true;
            Arena("surrender", "\"duel\":" + _duelNo() + ",\"seq\":" + _seq + ",\"type\":" + ArenaJson.Write(_type)
                + ",\"failure\":" + ArenaJson.Write(failure) + ",\"reason\":" + ArenaJson.Write(reason));
            Event("surrender", D("failure", failure, "reason", reason, "decisionType", _type, "seq", _seq));
            _brain.Flush(1000);
            _conn.Send(CtosMessage.Surrender);
        }

        /// <summary>An exception in a stock (non-decision) handler: the bot's board is wrong, so the match ends here.</summary>
        public void OnStockError(Exception ex)
        {
            Fatal("state_desync", ex);
        }

        /// <summary>The guard itself failed while answering: nothing safe is left.</summary>
        public void Fatal(string failure, Exception ex)
        {
            string where = ex.StackTrace == null ? "" : ex.StackTrace.Trim().Split('\n')[0].Trim();
            string reason = ex.GetType().Name + ": " + ex.Message + (where.Length > 0 ? " " + where : "");
            Logger.WriteErrorLine("Arena fatal " + failure + ": " + ex);
            Arena("error", "\"duel\":" + _duelNo() + ",\"failure\":" + ArenaJson.Write(failure) + ",\"reason\":" + ArenaJson.Write(reason));
            Event("error", D("failure", failure, "reason", reason));
            _brain.Flush(2000);
            Environment.Exit(4);
        }

        // ------------------------------------------------------------------------------------ structural default

        /// <summary>
        /// Legal default for a decision packet (whole STOC payload, first byte = StocMessage). Throws when no legal
        /// answer can be derived (the caller surrenders).
        /// </summary>
        public static byte[] StructuralDefault(byte[] packet, bool isFirst, out CtosMessage reply)
        {
            reply = CtosMessage.Response;
            if (packet == null)
                throw new InvalidDataException("no packet kept");
            using (BinaryReader r = new BinaryReader(new MemoryStream(packet, false)))
            {
                StocMessage id = (StocMessage)r.ReadByte();
                if (id == StocMessage.SelectHand)
                {
                    reply = CtosMessage.HandResult;
                    return new byte[] { 1 };
                }
                if (id == StocMessage.SelectTp)
                {
                    reply = CtosMessage.TpResult;
                    return new byte[] { 1 };
                }
                if (id != StocMessage.GameMsg)
                    throw new InvalidDataException("not a decision packet: " + id);
                GameMessage msg = (GameMessage)r.ReadByte();
                switch (msg)
                {
                    case GameMessage.SelectIdleCmd: return DefaultIdle(r);
                    case GameMessage.SelectBattleCmd: return DefaultBattle(r);
                    case GameMessage.SelectCard:
                    case GameMessage.SelectTribute: return DefaultCard(r);
                    case GameMessage.SelectUnselect: return DefaultUnselect(r);
                    case GameMessage.SelectChain: return DefaultChain(r);
                    case GameMessage.SelectCounter: return DefaultCounter(r);
                    case GameMessage.SelectDisfield:
                    case GameMessage.SelectPlace: return DefaultPlace(r, isFirst);
                    case GameMessage.SelectEffectYn:
                    case GameMessage.SelectYesNo:
                    case GameMessage.SelectOption:
                    case GameMessage.AnnounceNumber: return I32(0);
                    case GameMessage.SelectPosition: return DefaultPosition(r);
                    case GameMessage.SelectSum: return DefaultSum(r);
                    case GameMessage.AnnounceAttrib:
                    case GameMessage.AnnounceRace: return DefaultBits(r);
                    case GameMessage.AnnounceCard: return DefaultAnnounceCard(r);
                    case GameMessage.SortCard: return DefaultSort(r);
                    case GameMessage.SortChain: return I32(-1);
                    case GameMessage.RockPaperScissors: return I32(1);
                    default: throw new InvalidDataException("not a decision message: " + msg);
                }
            }
        }

        private static byte[] DefaultIdle(BinaryReader r)
        {
            r.ReadByte(); // player
            int firstList = -1;
            for (int k = 0; k < 5; k++)
            {
                int count = r.ReadInt32();
                if (count > 0 && firstList < 0)
                    firstList = k;
                Skip(r, count * (k == 2 ? 7 : 10)); // code, con, loc, seq (byte for repos, else i32)
            }
            int act = r.ReadInt32();
            Skip(r, act * 19); // code, con, loc, seq i32, desc i64, optype
            bool battle = r.ReadByte() != 0;
            bool end = r.ReadByte() != 0;
            bool shuffle = r.ReadByte() != 0;
            if (battle) return I32(6);
            if (end) return I32(7);
            if (shuffle) return I32(8);
            if (firstList >= 0) return I32(firstList);
            if (act > 0) return I32(5);
            throw new InvalidDataException("idle command offers nothing");
        }

        private static byte[] DefaultBattle(BinaryReader r)
        {
            r.ReadByte(); // player
            int act = r.ReadInt32();
            Skip(r, act * 19);
            int atk = r.ReadInt32();
            Skip(r, atk * 8); // code, con, loc, seq byte, direct
            bool main2 = r.ReadByte() != 0;
            bool end = r.ReadByte() != 0;
            if (main2) return I32(2);
            if (end) return I32(3);
            if (act > 0) return I32(0);
            if (atk > 0) return I32(1);
            throw new InvalidDataException("battle command offers nothing");
        }

        private static byte[] DefaultCard(BinaryReader r)
        {
            r.ReadByte(); // player
            bool cancelable = r.ReadByte() != 0;
            int min = r.ReadInt32();
            r.ReadInt32(); // max
            int count = r.ReadInt32();
            int take = Math.Max(0, Math.Min(min, count));
            if (take == 0 && cancelable)
                return I32(-1);
            int[] v = new int[2 + take];
            v[1] = take;
            for (int i = 0; i < take; i++)
                v[2 + i] = i;
            return I32(v);
        }

        private static byte[] DefaultUnselect(BinaryReader r)
        {
            r.ReadByte(); // player
            bool finishable = r.ReadByte() != 0;
            r.ReadByte(); // cancelable
            r.ReadInt32(); // min
            r.ReadInt32(); // max
            int count = r.ReadInt32();
            if (finishable || count == 0)
                return I32(-1);
            return I32(1, 0);
        }

        private static byte[] DefaultChain(BinaryReader r)
        {
            r.ReadByte(); // player
            r.ReadByte(); // specount
            bool forced = r.ReadByte() != 0;
            r.ReadInt32(); // hint1
            r.ReadInt32(); // hint2
            int count = r.ReadInt32();
            return forced && count > 0 ? I32(0) : I32(-1);
        }

        private static byte[] DefaultCounter(BinaryReader r)
        {
            r.ReadByte(); // player
            r.ReadInt16(); // counter type
            long mark = r.BaseStream.Position;
            int quantity = r.ReadInt32();
            int count = r.ReadByte();
            if (Remaining(r) != count * 9L)
            {
                r.BaseStream.Position = mark; // i16 quantity layout
                quantity = r.ReadInt16();
                count = r.ReadByte();
            }
            byte[] bytes = new byte[count * 2];
            int left = quantity;
            for (int i = 0; i < count; i++)
            {
                r.ReadInt32(); // code
                r.ReadByte(); // con
                r.ReadByte(); // loc
                r.ReadByte(); // seq
                int have = r.ReadInt16();
                int take = Math.Max(0, Math.Min(have, left));
                left -= take;
                bytes[i * 2] = (byte)(take & 0xff);
                bytes[i * 2 + 1] = (byte)((take >> 8) & 0xff);
            }
            return bytes;
        }

        private static byte[] DefaultPlace(BinaryReader r, bool isFirst)
        {
            r.ReadByte(); // player
            int min = r.ReadByte();
            int free = ~r.ReadInt32(); // the packet marks unavailable zones
            List<int[]> zones = new List<int[]>();
            for (int b = 0; b < 32; b++)
            {
                if (((free >> b) & 1) == 0)
                    continue;
                int con = b < 16 ? 0 : 1;
                int z = b & 15;
                int loc, seq;
                if (z < 7) { loc = 0x04; seq = z; }
                else if (z >= 8) { loc = 0x08; seq = z - 8; }
                else continue;
                zones.Add(new int[] { isFirst ? con : 1 - con, loc, seq }); // same mapping as LlmGameAI.BuildPlace
            }
            if (zones.Count == 0)
                throw new InvalidDataException("no free zone");
            int need = Math.Max(1, Math.Min(min, zones.Count));
            byte[] bytes = new byte[need * 3];
            for (int i = 0; i < need; i++)
            {
                bytes[i * 3] = (byte)zones[i][0];
                bytes[i * 3 + 1] = (byte)zones[i][1];
                bytes[i * 3 + 2] = (byte)zones[i][2];
            }
            return bytes;
        }

        private static byte[] DefaultPosition(BinaryReader r)
        {
            r.ReadByte(); // player
            r.ReadInt32(); // code
            int mask = r.ReadByte();
            for (int bit = 1; bit <= 8; bit <<= 1)
                if ((mask & bit) != 0)
                    return I32(bit);
            throw new InvalidDataException("no position offered");
        }

        private static byte[] DefaultSum(BinaryReader r)
        {
            r.ReadByte(); // player
            int mode = r.ReadByte(); // 0 exact, 1 at least
            int target = r.ReadInt32();
            int min = r.ReadInt32();
            int max = r.ReadInt32();
            int mand = 0;
            int mandSum = 0;
            List<int[]> sel = new List<int[]>(); // low, high (0 = single value)
            for (int j = 0; j < 2; j++)
            {
                int count = r.ReadInt32();
                for (int i = 0; i < count; i++)
                {
                    r.ReadInt32(); // code
                    r.ReadByte(); // con
                    r.ReadByte(); // loc
                    r.ReadInt32(); // seq
                    r.ReadInt32(); // position (core 11 sends the full location info)
                    int param = r.ReadInt32();
                    int low = param & 0xffff;
                    int high = param >> 16;
                    if (high > 0 && low > high) { int t = low; low = high; high = t; }
                    if (j == 0) { mand++; mandSum += low; }
                    else sel.Add(new int[] { low, high });
                }
            }
            if (max <= 0) max = 99;
            int n = sel.Count;
            int minN = Math.Max(0, Math.Min(min, n));
            int maxN = Math.Max(minN, Math.Min(max, n));
            List<int> ids = FindSubset(sel, mode, target - mandSum, minN, maxN);
            int[] v = new int[2 + ids.Count]; // same layout as LlmGameAI.BuildSum: type 0, count, selectable indexes
            v[1] = ids.Count;
            for (int i = 0; i < ids.Count; i++)
                v[2 + i] = ids[i];
            return I32(v);
        }

        /// <summary>Smallest subset (first in index order) that meets the target; greedy prefix when none is found.</summary>
        private static List<int> FindSubset(List<int[]> sel, int mode, int rest, int minN, int maxN)
        {
            int budget = 200000;
            for (int size = minN; size <= maxN; size++)
            {
                List<int> pick = new List<int>();
                if (Search(sel, mode, rest, size, 0, pick, ref budget))
                    return pick;
                if (budget <= 0)
                    break;
            }
            List<int> greedy = new List<int>();
            int sum = 0;
            for (int i = 0; i < sel.Count && greedy.Count < maxN; i++)
            {
                if (greedy.Count >= minN && sum >= rest)
                    break;
                greedy.Add(i);
                sum += sel[i][0];
            }
            return greedy;
        }

        private static bool Search(List<int[]> sel, int mode, int rest, int size, int from, List<int> pick, ref int budget)
        {
            if (--budget <= 0)
                return false;
            if (pick.Count == size)
                return SumOk(sel, pick, mode, rest);
            for (int i = from; i <= sel.Count - (size - pick.Count); i++)
            {
                pick.Add(i);
                if (Search(sel, mode, rest, size, i + 1, pick, ref budget))
                    return true;
                pick.RemoveAt(pick.Count - 1);
                if (budget <= 0)
                    return false;
            }
            return false;
        }

        private static bool SumOk(List<int[]> sel, List<int> pick, int mode, int rest)
        {
            if (mode == 0)
            {
                // every card counts as its low or its high value: is `rest` reachable?
                HashSet<int> sums = new HashSet<int>();
                sums.Add(0);
                foreach (int i in pick)
                {
                    HashSet<int> next = new HashSet<int>();
                    foreach (int s in sums)
                    {
                        next.Add(s + sel[i][0]);
                        if (sel[i][1] > 0)
                            next.Add(s + sel[i][1]);
                    }
                    sums = next;
                }
                return sums.Contains(rest);
            }
            // at least: reaches the target with the high values and no card is superfluous
            int all = 0;
            foreach (int i in pick)
                all += Math.Max(sel[i][0], sel[i][1]);
            if (all < rest)
                return false;
            foreach (int i in pick)
                if (all - Math.Max(sel[i][0], sel[i][1]) >= rest)
                    return false;
            return true;
        }

        private static byte[] DefaultBits(BinaryReader r)
        {
            r.ReadByte(); // player
            int count = r.ReadByte();
            bool wide = Remaining(r) >= 8;
            long available = wide ? r.ReadInt64() : r.ReadInt32();
            long sum = 0;
            int taken = 0;
            for (int b = 0; b < (wide ? 64 : 32) && taken < count; b++)
            {
                if (((available >> b) & 1L) == 0)
                    continue;
                sum |= 1L << b;
                taken++;
            }
            if (taken < count)
                throw new InvalidDataException("announce offers " + taken + " of " + count + " bits");
            return wide ? BitConverter.GetBytes(sum) : I32((int)sum);
        }

        private static byte[] DefaultAnnounceCard(BinaryReader r)
        {
            r.ReadByte(); // player
            int count = r.ReadByte();
            if (count > 0 && Remaining(r) == count * 8L)
            {
                long previous = 0;
                for (int i = 0; i < count; i++)
                {
                    long token = r.ReadInt64();
                    if (token == OPCODE_ISCODE && previous > 0 && (previous & OPCODE_MASK) == 0 && previous <= int.MaxValue)
                        return I32((int)previous);
                    previous = token;
                }
            }
            throw new InvalidDataException("announce card: no code in the packet's filter");
        }

        private static byte[] DefaultSort(BinaryReader r)
        {
            r.ReadByte(); // player
            int count = r.ReadInt32();
            byte[] bytes = new byte[count];
            for (int i = 0; i < count; i++)
                bytes[i] = (byte)i;
            return bytes;
        }

        /// <summary>Debug ArenaBadAnswerAt: same length, every byte 0x7F (out of range for every reply type).</summary>
        private byte[] Spoil(byte[] valid)
        {
            _badLeft--;
            _traceLeft = 6;
            Arena("bad_answer", "\"duel\":" + _duelNo() + ",\"seq\":" + _seq + ",\"type\":" + ArenaJson.Write(_type));
            byte[] bad = new byte[Math.Max(4, valid.Length)];
            for (int i = 0; i < bad.Length; i++)
                bad[i] = 0x7F;
            return bad;
        }

        // ---------------------------------------------------------------------------------------------- helpers

        private static bool SameBytes(byte[] a, byte[] b)
        {
            if (a == null || b == null || a.Length != b.Length)
                return false;
            for (int i = 0; i < a.Length; i++)
                if (a[i] != b[i])
                    return false;
            return true;
        }

        private static void Skip(BinaryReader r, long bytes)
        {
            if (bytes < 0 || bytes > Remaining(r))
                throw new EndOfStreamException("packet shorter than its own counts");
            r.BaseStream.Position += bytes;
        }

        private static long Remaining(BinaryReader r)
        {
            return r.BaseStream.Length - r.BaseStream.Position;
        }

        private static byte[] I32(params int[] values)
        {
            byte[] bytes = new byte[values.Length * 4];
            for (int i = 0; i < values.Length; i++)
                Array.Copy(BitConverter.GetBytes(values[i]), 0, bytes, i * 4, 4);
            return bytes;
        }

        private void Event(string type, Dictionary<string, object> data)
        {
            _brain.Event(D("matchId", _matchId, "duel", _duelNo(), "playerId", _playerId, "type", type,
                "turn", _duel.Turn, "data", data));
        }

        private static void Arena(string evt, string fields)
        {
            Console.WriteLine("ARENA {\"event\":\"" + evt + "\"" + (fields != null ? "," + fields : "") + "}");
            Console.Out.Flush();
        }

        private static Dictionary<string, object> D(params object[] kv)
        {
            Dictionary<string, object> d = new Dictionary<string, object>();
            for (int i = 0; i + 1 < kv.Length; i += 2)
                if (kv[i + 1] != null)
                    d[(string)kv[i]] = kv[i + 1];
            return d;
        }
    }
}
