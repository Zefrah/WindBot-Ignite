using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using YGOSharp.Network;
using YGOSharp.Network.Enums;
using YGOSharp.OCGWrapper.Enums;

namespace WindBot.Game
{
    /// <summary>
    /// ygo-llm-arena add-on: every real game decision goes to the brain (POST /decide), everything else to
    /// POST /events. Active only with BrainUrl; without it WindBot is the stock bot.
    ///
    /// Arguments (key=value, see BrainClient for the transport):
    ///   BrainUrl=http://127.0.0.1:4100   brain base URL, empty = add-on off
    ///   PlayerId=id                      who this bot is for the brain (default: Name)
    ///   MatchId=id                       match id for the logs (default: Notes)
    ///   BrainTimeout=s                   /decide timeout in seconds, default 420 (brain budget DECIDE_BUDGET_MS 400 s + margin)
    ///
    /// Hook: GameBehavior.OnPacket calls OnPacket() first. For a decision message this class parses the packet ITSELF
    /// (same layouts as the stock handlers in GameBehavior.cs), builds the DecisionRequest of
    /// brain/src/decide/decision.types.ts, validates the brain's answer and sends the reply built from the packet's own
    /// option indexes (never from ClientCard lookups), then returns true: the stock handler is skipped. Stock decision
    /// handlers only fill AI helper fields (ActionIndex, SelectSeq, ...) and reset _select_hint, none of which the
    /// brain path needs; this class tracks the hint itself.
    /// For every other message it only reports an event and returns false, so the stock handler still runs and keeps
    /// the ClientField state (_duel) current. If the brain is unavailable (BrainUnavailableException: transport failure, source fallback or invalid answer),
    /// the packet cannot be parsed or anything else fails, ArenaGuard answers the decision with a structural default
    /// (source "fallback") or surrenders (OnError=surrender); the stock GameAI never answers while BrainUrl is set.
    /// All answers are sent through ArenaGuard.Answer (ask/answered watchdog events, one answer per decision).
    ///
    /// Hidden information: the snapshot is built from the asking player's view. The opponent's hand is a count,
    /// face-down opponent cards have code 0, deck contents/order never appear. Option cards keep the packet's own code
    /// (revealed cards show); an opponent code 0 is filled from the tracked field only where the place is public
    /// (graveyard, face-up field or banished), because selection lists send 0 even for public opponent cards. Where the engine answers and no choice exists, the bot answers locally (source "forced",
    /// reported via /events and as ARENA decision event).
    /// ARENA stdout events added: {"event":"decision","duel","seq","type","source":"brain|forced|fallback"},
    /// parse_warn (packet had unread bytes: layout differs from the stock handler), llm_error.
    /// </summary>
    public class LlmGameAI
    {
        private readonly YGOClient _conn;
        private readonly Duel _duel;
        private readonly BrainClient _brain;
        private readonly string _matchId;
        private readonly string _playerId;
        private readonly Random _rand = new Random();
        private int _finished;   // duels completed in this match
        private int _seq;        // decisions in the current duel
        private int _chainLink;  // chain links announced since the last MSG_CHAIN_END
        private long _hint;      // last MSG_HINT select hint
        private bool _deciding;  // the packet being handled is a decision (guard answers when handling fails)
        private bool _asked;     // the guard knows about the decision of this packet
        private string _decisionType;
        private byte[] _raw;     // the packet being handled, kept for the guard's structural default
        private readonly ArenaGuard _guard;
        private Deck _deck;      // this bot's own deck (codes), set by GameBehavior; sent with duel_start

        private class Pending
        {
            public string Type;
            public int Seq;
            public int Min = 1;
            public int Max = 1;
            public bool Cancelable;
            public List<object> Options = new List<object>();
            public Dictionary<string, object> Extra;
            public int CancelId = -1;               // SELECT_CARD / TRIBUTE: option that must be answered alone
            public bool Permutation;                // SORT_CARD: answer orders every option
            public int[] CounterMax;                // SELECT_COUNTER: counters per option
            public int Quantity;
            public bool NeedCardCode;               // ANNOUNCE_CARD
            public int[] ForcedIds;                 // set = answered locally
            public int[] ForcedCounts;
            public byte[] ForcedBytes;              // set = answered locally with exactly these bytes
            public Func<List<int>, List<int>, long, byte[]> Encode;
            public CtosMessage Reply = CtosMessage.Response;
            public List<int> AnsIds;
            public List<int> AnsCounts;
            public long AnsCode;
        }

        private class Loc
        {
            public int Con;   // 0 = this bot, 1 = opponent
            public int Where; // CardLocation bits
            public int Seq;
            public int Pos;
        }

        public static LlmGameAI Create(YGOClient connection, Duel duel)
        {
            string url = Config.GetString("BrainUrl");
            if (string.IsNullOrEmpty(url))
                return null;
            string name = Config.GetString("Name", "WindBot");
            return new LlmGameAI(connection, duel,
                new BrainClient(url, Config.GetInt("BrainTimeout", 420)),
                Config.GetString("MatchId", Config.GetString("Notes", "")),
                Config.GetString("PlayerId", name));
        }

        private LlmGameAI(YGOClient conn, Duel duel, BrainClient brain, string matchId, string playerId)
        {
            _conn = conn;
            _duel = duel;
            _brain = brain;
            _matchId = matchId;
            _playerId = playerId;
            _guard = new ArenaGuard(conn, duel, brain, matchId, playerId, delegate() { return CurrentDuel; });
        }

        /// <summary>Hook for GameBehavior.OnPacket: an exception in a stock handler is fatal while the brain plays.</summary>
        public void OnStockError(Exception ex)
        {
            _guard.OnStockError(ex);
        }

        // ------------------------------------------------------------------------------------------------ entry

        /// <summary>True when the packet was a decision and has been answered here; the stream is rewound either way.</summary>
        public bool OnPacket(BinaryReader reader)
        {
            Stream stream = reader.BaseStream;
            long start = stream.Position;
            bool handled = false;
            string what = "?";
            _deciding = false;
            _asked = false;
            _decisionType = null;
            _raw = null;
            try
            {
                StocMessage id = (StocMessage)reader.ReadByte();
                what = id.ToString();
                if (id == StocMessage.SelectHand || id == StocMessage.SelectTp)
                {
                    _deciding = true;
                    _decisionType = id == StocMessage.SelectHand ? "ROCK_PAPER_SCISSORS" : "SELECT_TP";
                    _raw = ((MemoryStream)stream).ToArray();
                }
                switch (id)
                {
                    case StocMessage.GameMsg:
                        GameMessage msg = (GameMessage)reader.ReadByte();
                        what = msg.ToString();
                        handled = OnGameMessage(msg, reader);
                        break;
                    case StocMessage.SelectHand:
                        handled = Resolve(RockPaperScissors(true, reader));
                        break;
                    case StocMessage.SelectTp:
                        handled = Resolve(SelectTp());
                        break;
                    case StocMessage.DuelEnd:
                        _brain.Flush(2000);
                        break;
                }
            }
            catch (Exception ex)
            {
                handled = false;
                EmitArena("llm_error", "\"msg\":" + ArenaJson.Write(what) + ",\"error\":" + ArenaJson.Write(ex.GetType().Name + ": " + ex.Message));
                if (_deciding)
                {
                    // brain unavailable, invalid answer, parse or snapshot error: the guard answers from the raw packet
                    try
                    {
                        if (!_asked)
                            _guard.Ask(_decisionType ?? what, ++_seq, _raw, true);
                        handled = _guard.Fallback(ex.GetType().Name + ": " + ex.Message);
                    }
                    catch (Exception inner)
                    {
                        _guard.Fatal("guard_failed", inner);
                    }
                }
            }
            stream.Position = start;
            return handled;
        }

        private bool OnGameMessage(GameMessage msg, BinaryReader r)
        {
            _guard.OnGameMessage(msg);
            _decisionType = ArenaGuard.TypeName(msg);
            if (_decisionType != null)
            {
                _deciding = true;
                _raw = ((MemoryStream)r.BaseStream).ToArray();
            }
            switch (msg)
            {
                case GameMessage.SelectIdleCmd: return Decide(msg, r, BuildIdle);
                case GameMessage.SelectBattleCmd: return Decide(msg, r, BuildBattle);
                case GameMessage.SelectCard: return Decide(msg, r, delegate(BinaryReader x) { return BuildCard(x, false); });
                case GameMessage.SelectTribute: return Decide(msg, r, delegate(BinaryReader x) { return BuildCard(x, true); });
                case GameMessage.SelectUnselect: return Decide(msg, r, BuildUnselect);
                case GameMessage.SelectChain: return Decide(msg, r, BuildChain);
                case GameMessage.SelectCounter: return Decide(msg, r, BuildCounter);
                case GameMessage.SelectDisfield: return Decide(msg, r, delegate(BinaryReader x) { return BuildPlace(x, "SELECT_DISFIELD"); });
                case GameMessage.SelectPlace: return Decide(msg, r, delegate(BinaryReader x) { return BuildPlace(x, "SELECT_PLACE"); });
                case GameMessage.SelectEffectYn: return Decide(msg, r, BuildEffectYn);
                case GameMessage.SelectYesNo: return Decide(msg, r, BuildYesNo);
                case GameMessage.SelectOption: return Decide(msg, r, BuildOption);
                case GameMessage.SelectPosition: return Decide(msg, r, BuildPosition);
                case GameMessage.SelectSum: return Decide(msg, r, BuildSum);
                case GameMessage.AnnounceAttrib: return Decide(msg, r, delegate(BinaryReader x) { return BuildAnnounceBits(x, "ANNOUNCE_ATTRIB"); });
                case GameMessage.AnnounceRace: return Decide(msg, r, delegate(BinaryReader x) { return BuildAnnounceBits(x, "ANNOUNCE_RACE"); });
                case GameMessage.AnnounceNumber: return Decide(msg, r, BuildAnnounceNumber);
                case GameMessage.AnnounceCard: return Decide(msg, r, BuildAnnounceCard);
                case GameMessage.SortCard: return Decide(msg, r, delegate(BinaryReader x) { return BuildSort(x, "SORT_CARD"); });
                case GameMessage.SortChain: return Decide(msg, r, delegate(BinaryReader x) { return BuildSort(x, "SORT_CHAIN"); });
                case GameMessage.RockPaperScissors: return Resolve(RockPaperScissors(false, r));
                default:
                    OnEvent(msg, r);
                    return false;
            }
        }

        private bool Decide(GameMessage msg, BinaryReader r, Func<BinaryReader, Pending> build)
        {
            Pending p = build(r);
            long left = Remaining(r);
            if (left != 0)
                EmitArena("parse_warn", "\"msg\":" + ArenaJson.Write(msg.ToString()) + ",\"left\":" + left);
            return Resolve(p);
        }

        // ---------------------------------------------------------------------------------------------- resolve

        private bool Resolve(Pending p)
        {
            p.Seq = ++_seq;
            bool local = p.ForcedBytes != null || p.ForcedIds != null;
            _guard.Ask(p.Type, p.Seq, _raw, !local);
            _asked = true;
            if (_guard.ConsumeRetryDefault())
                return _guard.Fallback("MSG_RETRY: the engine rejected the previous answer"); // our answer may have been wrong
            int resend = _guard.ConsumeResend();
            if (resend == ArenaGuard.ResendDefault)
                return _guard.Fallback("select re-sent: the engine may have rejected the previous answer");
            if (local)
            {
                byte[] bytes = p.ForcedBytes;
                List<int> ids = p.ForcedIds != null ? new List<int>(p.ForcedIds) : new List<int>();
                if (bytes == null)
                    bytes = p.Encode(ids, p.ForcedCounts != null ? new List<int>(p.ForcedCounts) : null, 0);
                if (!_guard.Answer(p.Reply, bytes, "forced", ids))
                    return true;
                SendEvent("decision", D("decisionType", p.Type, "source", "forced", "seq", p.Seq, "optionIds", ids));
                EmitDecision(p, "forced");
                return true;
            }

            // A brain failure (BrainUnavailableException after BrainClient's one retry) propagates to OnPacket, where
            // the guard answers with the structural default.
            _guard.BeforeBrain();
            List<int> rejected = resend == ArenaGuard.ResendReask ? _guard.LastIds : null;
            Dictionary<string, object> request = BuildRequest(p);
            if (resend == ArenaGuard.ResendReask)
                request["retryReason"] = "engine rejected the previous answer";
            // BrainUnavailableException (transport failure, source fallback, invalid answer) propagates: structural default
            _brain.Decide(request, delegate(Dictionary<string, object> a) { return Check(p, a); });
            _hint = 0;
            if (rejected != null && SameIds(rejected, p.AnsIds, p.Permutation))
                return _guard.Fallback("the brain repeated the answer the engine rejected");
            if (!_guard.Answer(p.Reply, p.Encode(p.AnsIds, p.AnsCounts, p.AnsCode), "brain", p.AnsIds))
                return true; // the watchdog answered while the brain was thinking: the late answer is dropped
            EmitDecision(p, "brain");
            return true;
        }

        /// <summary>Same answer? Order matters only for permutations (SORT_*), a set of picks is compared sorted.</summary>
        private static bool SameIds(List<int> a, List<int> b, bool ordered)
        {
            if (a == null || b == null || a.Count != b.Count)
                return false;
            if (!ordered)
            {
                a = new List<int>(a);
                b = new List<int>(b);
                a.Sort();
                b.Sort();
            }
            for (int i = 0; i < a.Count; i++)
                if (a[i] != b[i])
                    return false;
            return true;
        }

        /// <summary>Local validation of the brain's answer; returns an error text or null (fills Ans*).</summary>
        private string Check(Pending p, Dictionary<string, object> a)
        {
            List<int> ids = ToInts(a.ContainsKey("optionIds") ? a["optionIds"] : null);
            if (ids == null)
                return "optionIds missing";
            int n = p.Options.Count;
            HashSet<int> seen = new HashSet<int>();
            foreach (int id in ids)
            {
                if (id < 0 || id >= n)
                    return "unknown option id " + id;
                if (!seen.Add(id))
                    return "duplicate option id " + id;
            }
            if (p.CancelId >= 0 && ids.Contains(p.CancelId))
            {
                if (ids.Count != 1)
                    return "cancel must be answered alone";
            }
            else if (p.Permutation)
            {
                if (ids.Count != n)
                    return "order must contain every option";
            }
            else if (ids.Count < p.Min || ids.Count > p.Max)
                return "expected " + p.Min + ".." + p.Max + " ids, got " + ids.Count;

            List<int> counts = null;
            if (p.CounterMax != null)
            {
                counts = ToInts(a.ContainsKey("counts") ? a["counts"] : null);
                if (counts == null || counts.Count != ids.Count)
                    return "counts must match optionIds";
                int sum = 0;
                for (int i = 0; i < ids.Count; i++)
                {
                    if (counts[i] < 1 || counts[i] > p.CounterMax[ids[i]])
                        return "count out of range for option " + ids[i];
                    sum += counts[i];
                }
                if (sum != p.Quantity)
                    return "counts sum to " + sum + ", need " + p.Quantity;
            }
            long code = 0;
            if (p.NeedCardCode)
            {
                object c = a.ContainsKey("cardCode") ? a["cardCode"] : null;
                if (!(c is double) || (double)c < 1)
                    return "cardCode missing";
                code = (long)(double)c;
            }
            p.AnsIds = ids;
            p.AnsCounts = counts;
            p.AnsCode = code;
            return null;
        }

        private static List<int> ToInts(object value)
        {
            List<object> list = value as List<object>;
            if (list == null)
                return null;
            List<int> result = new List<int>();
            foreach (object item in list)
            {
                if (!(item is double))
                    return null;
                double d = (double)item;
                if (d != Math.Floor(d))
                    return null;
                result.Add((int)d);
            }
            return result;
        }

        private Dictionary<string, object> BuildRequest(Pending p)
        {
            return D("matchId", _matchId, "duel", CurrentDuel, "playerId", _playerId, "seq", p.Seq,
                "decisionType", p.Type, "hint", _hint, "min", p.Min, "max", p.Max, "cancelable", p.Cancelable,
                "state", BuildState(), "options", p.Options, "extra", p.Extra);
        }

        private int CurrentDuel { get { return _finished + 1; } }

        // ---------------------------------------------------------------------------------------- decision builders

        private Pending New(string type)
        {
            Pending p = new Pending();
            p.Type = type;
            return p;
        }

        private Dictionary<string, object> Add(Pending p, string action)
        {
            Dictionary<string, object> o = D("id", p.Options.Count, "action", action);
            p.Options.Add(o);
            return o;
        }

        private Pending BuildIdle(BinaryReader r)
        {
            r.ReadByte(); // player
            Pending p = New("SELECT_IDLECMD");
            List<int> values = new List<int>();
            string[] names = { "summon", "spsummon", "repos", "mset", "sset" };
            for (int k = 0; k < 5; k++)
            {
                int count = r.ReadInt32();
                for (int i = 0; i < count; i++)
                {
                    int code = r.ReadInt32();
                    int con = Local(r.ReadByte());
                    int loc = r.ReadByte();
                    int seq = k == 2 ? r.ReadByte() : r.ReadInt32();
                    Add(p, names[k])["card"] = PacketCard(code, con, loc, seq, 0);
                    values.Add((i << 16) + k);
                }
            }
            int actCount = r.ReadInt32();
            for (int i = 0; i < actCount; i++)
            {
                int code = r.ReadInt32();
                int con = Local(r.ReadByte());
                int loc = r.ReadByte();
                int seq = r.ReadInt32();
                long desc = r.ReadInt64();
                r.ReadByte(); // operation type
                Dictionary<string, object> o = Add(p, "activate");
                o["card"] = PacketCard(code, con, loc, seq, 0);
                o["desc"] = desc;
                values.Add((i << 16) + 5);
            }
            bool canBattle = r.ReadByte() != 0;
            bool canEnd = r.ReadByte() != 0;
            bool canShuffle = r.ReadByte() != 0;
            if (canBattle) { Add(p, "battle"); values.Add(6); }
            if (canEnd) { Add(p, "end"); values.Add(7); }
            if (canShuffle) { Add(p, "shuffle"); values.Add(8); }
            int[] table = values.ToArray();
            p.Encode = delegate(List<int> ids, List<int> counts, long code) { return I32(table[ids[0]]); };
            return p;
        }

        private Pending BuildBattle(BinaryReader r)
        {
            r.ReadByte(); // player
            Pending p = New("SELECT_BATTLECMD");
            List<int> values = new List<int>();
            int count = r.ReadInt32();
            for (int i = 0; i < count; i++)
            {
                int code = r.ReadInt32();
                int con = Local(r.ReadByte());
                int loc = r.ReadByte();
                int seq = r.ReadInt32();
                long desc = r.ReadInt64();
                r.ReadByte(); // operation type
                Dictionary<string, object> o = Add(p, "activate");
                o["card"] = PacketCard(code, con, loc, seq, 0);
                o["desc"] = desc;
                values.Add((i << 16) + 0);
            }
            count = r.ReadInt32();
            for (int i = 0; i < count; i++)
            {
                int code = r.ReadInt32();
                int con = Local(r.ReadByte());
                int loc = r.ReadByte();
                int seq = r.ReadByte();
                bool direct = r.ReadByte() > 0;
                Dictionary<string, object> o = Add(p, "attack");
                o["card"] = PacketCard(code, con, loc, seq, 0);
                o["directAttack"] = direct;
                values.Add((i << 16) + 1);
            }
            if (r.ReadByte() != 0) { Add(p, "main2"); values.Add(2); }
            if (r.ReadByte() != 0) { Add(p, "end"); values.Add(3); }
            int[] table = values.ToArray();
            p.Encode = delegate(List<int> ids, List<int> counts, long code) { return I32(table[ids[0]]); };
            if (table.Length == 1)
                p.ForcedIds = new int[] { 0 };
            return p;
        }

        private Pending BuildCard(BinaryReader r, bool tribute)
        {
            r.ReadByte(); // player
            bool cancelable = r.ReadByte() != 0;
            int min = r.ReadInt32();
            int max = r.ReadInt32();
            int count = r.ReadInt32();
            Pending p = New(tribute ? "SELECT_TRIBUTE" : "SELECT_CARD");
            for (int i = 0; i < count; i++)
            {
                int code = r.ReadInt32();
                int con = Local(r.ReadByte());
                int loc = r.ReadByte();
                int seq = r.ReadInt32();
                int pos = 0;
                if (!tribute)
                    pos = r.ReadInt32();
                else
                    r.ReadByte(); // release param
                Add(p, "pick")["card"] = PacketCard(code, con, loc, seq, pos);
            }
            p.Cancelable = cancelable;
            p.Min = Math.Max(0, Math.Min(min, count));
            p.Max = Math.Max(p.Min, Math.Min(max, count));
            if (cancelable)
            {
                Add(p, "cancel"); // id == count
                p.CancelId = count;
            }
            p.Encode = delegate(List<int> ids, List<int> counts, long code)
            {
                if (ids.Count == 0 && cancelable || ids.Count == 1 && ids[0] == count && cancelable)
                    return I32(-1);
                List<int> v = new List<int>();
                v.Add(0);
                v.Add(ids.Count);
                v.AddRange(ids);
                return I32(v.ToArray());
            };
            if (!cancelable && count == p.Min && count == p.Max)
            {
                int[] all = new int[count];
                for (int i = 0; i < count; i++) all[i] = i;
                p.ForcedIds = all;
            }
            return p;
        }

        private Pending BuildUnselect(BinaryReader r)
        {
            r.ReadByte(); // player
            bool finishable = r.ReadByte() != 0;
            bool cancelable = r.ReadByte() != 0;
            r.ReadInt32(); // min (ignored like the stock handler)
            r.ReadInt32(); // max
            Pending p = New("SELECT_UNSELECT_CARD");
            int count = r.ReadInt32();
            for (int i = 0; i < count; i++)
            {
                int code = r.ReadInt32();
                Loc l = ReadLoc(r);
                Add(p, "select")["card"] = PacketCard(code, l.Con, l.Where, l.Seq, l.Pos);
            }
            int count2 = r.ReadInt32();
            List<object> selected = new List<object>();
            for (int i = 0; i < count2; i++)
            {
                int code = r.ReadInt32();
                Loc l = ReadLoc(r);
                selected.Add(PacketCard(code, l.Con, l.Where, l.Seq, l.Pos));
            }
            if (finishable) Add(p, "finish");
            else if (cancelable) Add(p, "cancel");
            p.Cancelable = cancelable || finishable;
            p.Extra = D("selected", selected);
            p.Encode = delegate(List<int> ids, List<int> counts, long code)
            {
                return ids[0] < count ? I32(1, ids[0]) : I32(-1);
            };
            if (p.Options.Count == 1)
                p.ForcedIds = new int[] { 0 };
            return p;
        }

        private Pending BuildChain(BinaryReader r)
        {
            r.ReadByte(); // player
            r.ReadByte(); // specount
            bool forced = r.ReadByte() != 0;
            r.ReadInt32(); // hint1
            r.ReadInt32(); // hint2
            int count = r.ReadInt32();
            Pending p = New("SELECT_CHAIN");
            for (int i = 0; i < count; i++)
            {
                int code = r.ReadInt32();
                Loc l = ReadLoc(r);
                long desc = r.ReadInt64();
                if (desc == 221) // trigger effect, like the stock handler
                    desc = 0;
                r.ReadByte(); // operation type
                Dictionary<string, object> o = Add(p, "activate");
                o["card"] = PacketCard(code, l.Con, l.Where, l.Seq, l.Pos);
                o["desc"] = desc;
            }
            if (!forced && count > 0)
                Add(p, "decline");
            p.Extra = D("forced", forced);
            p.Encode = delegate(List<int> ids, List<int> counts, long code)
            {
                return ids[0] < count ? I32(ids[0]) : I32(-1);
            };
            if (count == 0)
                p.ForcedBytes = I32(-1);
            else if (count == 1 && forced)
                p.ForcedIds = new int[] { 0 };
            return p;
        }

        private Pending BuildCounter(BinaryReader r)
        {
            r.ReadByte(); // player
            int type = r.ReadInt16();
            long mark = r.BaseStream.Position;
            int quantity = r.ReadInt32();
            int count = r.ReadByte();
            if (Remaining(r) != count * 9L)
            {
                // not the stock layout (i32 quantity): try an i16 quantity
                r.BaseStream.Position = mark;
                quantity = r.ReadInt16();
                count = r.ReadByte();
            }
            Pending p = New("SELECT_COUNTER");
            int[] have = new int[count];
            int total = 0;
            for (int i = 0; i < count; i++)
            {
                int code = r.ReadInt32();
                int con = Local(r.ReadByte());
                int loc = r.ReadByte();
                int seq = r.ReadByte();
                int num = r.ReadInt16();
                Dictionary<string, object> o = Add(p, "pick");
                o["card"] = PacketCard(code, con, loc, seq, 0);
                o["counters"] = num;
                have[i] = num;
                total += num;
            }
            p.Min = Math.Min(1, count);
            p.Max = count;
            p.CounterMax = have;
            p.Quantity = quantity;
            p.Extra = D("counterType", type, "quantity", quantity);
            p.Encode = delegate(List<int> ids, List<int> counts, long code)
            {
                int[] per = new int[count];
                for (int i = 0; i < ids.Count; i++)
                    per[ids[i]] = counts[i];
                byte[] bytes = new byte[count * 2];
                for (int i = 0; i < count; i++)
                {
                    bytes[i * 2] = (byte)(per[i] & 0xff);
                    bytes[i * 2 + 1] = (byte)((per[i] >> 8) & 0xff);
                }
                return bytes;
            };
            if (total == quantity && count > 0)
            {
                int[] all = new int[count];
                for (int i = 0; i < count; i++) all[i] = i;
                p.ForcedIds = all;
                p.ForcedCounts = have;
            }
            return p;
        }

        private Pending BuildPlace(BinaryReader r, string type)
        {
            r.ReadByte(); // player
            int min = r.ReadByte();
            int free = ~r.ReadInt32(); // the packet marks unavailable zones
            Pending p = New(type);
            List<int[]> zones = new List<int[]>(); // real player, location, sequence
            for (int b = 0; b < 32; b++)
            {
                if (((free >> b) & 1) == 0)
                    continue;
                int con = b < 16 ? 0 : 1;
                int z = b & 15;
                int loc, seq;
                if (z < 7) { loc = (int)CardLocation.MonsterZone; seq = z; }
                else if (z >= 8) { loc = (int)CardLocation.SpellZone; seq = z - 8; }
                else continue;
                Dictionary<string, object> o = Add(p, "pick");
                o["place"] = D("controller", con == 0 ? "self" : "opponent", "zone", ZoneOf(loc, seq), "sequence", seq);
                zones.Add(new int[] { Local(con), loc, seq }); // Local() is its own inverse: back to the packet's view
            }
            p.Min = Math.Max(1, Math.Min(min, zones.Count));
            p.Max = p.Min;
            p.Encode = delegate(List<int> ids, List<int> counts, long code)
            {
                byte[] bytes = new byte[ids.Count * 3];
                for (int i = 0; i < ids.Count; i++)
                {
                    bytes[i * 3] = (byte)zones[ids[i]][0];
                    bytes[i * 3 + 1] = (byte)zones[ids[i]][1];
                    bytes[i * 3 + 2] = (byte)zones[ids[i]][2];
                }
                return bytes;
            };
            if (zones.Count > 0 && zones.Count == p.Min)
            {
                int[] all = new int[zones.Count];
                for (int i = 0; i < all.Length; i++) all[i] = i;
                p.ForcedIds = all;
            }
            return p;
        }

        private Pending BuildEffectYn(BinaryReader r)
        {
            r.ReadByte(); // player
            int code = r.ReadInt32();
            Loc l;
            if (Remaining(r) >= 18)
                l = ReadLoc(r);
            else
            {
                // stock layout: controller, location, sequence, position as single bytes
                l = new Loc();
                l.Con = Local(r.ReadByte());
                l.Where = r.ReadByte();
                l.Seq = r.ReadByte();
                l.Pos = r.ReadByte();
            }
            long desc = r.ReadInt64();
            Pending p = New("SELECT_EFFECTYN");
            object card = PacketCard(code, l.Con, l.Where, l.Seq, l.Pos);
            Dictionary<string, object> yes = Add(p, "yes");
            yes["card"] = card; yes["desc"] = desc;
            Dictionary<string, object> no = Add(p, "no");
            no["card"] = card; no["desc"] = desc;
            p.Encode = delegate(List<int> ids, List<int> counts, long c) { return I32(ids[0] == 0 ? 1 : 0); };
            return p;
        }

        private Pending BuildYesNo(BinaryReader r)
        {
            r.ReadByte(); // player
            long desc = r.ReadInt64();
            Pending p = New("SELECT_YESNO");
            Add(p, "yes")["desc"] = desc;
            Add(p, "no")["desc"] = desc;
            p.Encode = delegate(List<int> ids, List<int> counts, long c) { return I32(ids[0] == 0 ? 1 : 0); };
            return p;
        }

        private Pending BuildOption(BinaryReader r)
        {
            r.ReadByte(); // player
            int count = r.ReadByte();
            Pending p = New("SELECT_OPTION");
            for (int i = 0; i < count; i++)
                Add(p, "pick")["desc"] = r.ReadInt64();
            p.Encode = delegate(List<int> ids, List<int> counts, long c) { return I32(ids[0]); };
            if (count == 1)
                p.ForcedIds = new int[] { 0 };
            return p;
        }

        private Pending BuildPosition(BinaryReader r)
        {
            r.ReadByte(); // player
            int code = r.ReadInt32();
            int mask = r.ReadByte();
            Pending p = New("SELECT_POSITION");
            List<int> bits = new List<int>();
            for (int bit = 1; bit <= 8; bit <<= 1)
            {
                if ((mask & bit) == 0)
                    continue;
                Add(p, "pick")["positionBit"] = bit;
                bits.Add(bit);
            }
            p.Extra = D("code", code);
            p.Encode = delegate(List<int> ids, List<int> counts, long c) { return I32(bits[ids[0]]); };
            if (bits.Count == 1)
                p.ForcedIds = new int[] { 0 };
            return p;
        }

        private Pending BuildSum(BinaryReader r)
        {
            r.ReadByte(); // player
            int mode = r.ReadByte(); // 0 exact, 1 at least
            int target = r.ReadInt32();
            int min = r.ReadInt32();
            int max = r.ReadInt32();
            Pending p = New("SELECT_SUM");
            List<object> mandatory = new List<object>();
            int mandatorySum = 0;
            for (int j = 0; j < 2; j++)
            {
                int count = r.ReadInt32();
                for (int i = 0; i < count; i++)
                {
                    int code = r.ReadInt32();
                    int con = Local(r.ReadByte());
                    int loc = r.ReadByte();
                    int seq = r.ReadInt32();
                    int sumPos = r.ReadInt32(); // core 11 sends the full location info (con, loc, seq i32, position i32)
                    int param = r.ReadInt32();
                    int low = param & 0xffff;
                    int high = param >> 16;
                    if (high > 0 && low > high) { int t = low; low = high; high = t; }
                    List<object> values = new List<object>();
                    values.Add(low);
                    if (high > 0) values.Add(high);
                    object card = PacketCard(code, con, loc, seq, sumPos);
                    if (j == 0)
                    {
                        mandatory.Add(D("card", card, "sumValues", values));
                        mandatorySum += low;
                    }
                    else
                    {
                        Dictionary<string, object> o = Add(p, "pick");
                        o["card"] = card;
                        o["sumValues"] = values;
                    }
                }
            }
            int n = p.Options.Count;
            int mand = mandatory.Count;
            if (max <= 0) max = 99;
            p.Min = Math.Max(0, Math.Min(min, n));
            p.Max = Math.Max(p.Min, Math.Min(max, n));
            p.Extra = D("mode", mode, "target", target, "mandatory", mandatory);
            // Reply layout: like SELECT_CARD (i32 type 0, i32 count, i32 index each), indexes into the selectable list.
            p.Encode = delegate(List<int> ids, List<int> counts, long c)
            {
                List<int> v = new List<int>();
                v.Add(0);
                v.Add(ids.Count);
                v.AddRange(ids);
                return I32(v.ToArray());
            };
            int rest = target - mandatorySum;
            if (mand > 0 && (mode == 0 ? rest == 0 : rest <= 0))
                p.ForcedIds = new int[0];
            return p;
        }

        private Pending BuildAnnounceBits(BinaryReader r, string type)
        {
            r.ReadByte(); // player
            int count = r.ReadByte();
            bool wide = Remaining(r) >= 8;
            long available = wide ? r.ReadInt64() : r.ReadInt32();
            Pending p = New(type);
            List<long> values = new List<long>();
            for (int b = 0; b < (wide ? 64 : 32); b++)
            {
                if (((available >> b) & 1L) == 0)
                    continue;
                Add(p, "pick")["value"] = 1L << b;
                values.Add(1L << b);
            }
            p.Min = Math.Min(count, values.Count);
            p.Max = p.Min;
            p.Extra = D("count", count);
            p.Encode = delegate(List<int> ids, List<int> counts, long c)
            {
                long sum = 0;
                foreach (int id in ids) sum |= values[id];
                return wide ? BitConverter.GetBytes(sum) : I32((int)sum);
            };
            if (values.Count > 0 && p.Min == values.Count)
            {
                int[] all = new int[values.Count];
                for (int i = 0; i < all.Length; i++) all[i] = i;
                p.ForcedIds = all;
            }
            return p;
        }

        private Pending BuildAnnounceNumber(BinaryReader r)
        {
            r.ReadByte(); // player
            int count = r.ReadByte();
            bool wide = count > 0 && Remaining(r) >= count * 8L;
            Pending p = New("ANNOUNCE_NUMBER");
            for (int i = 0; i < count; i++)
                Add(p, "pick")["value"] = wide ? r.ReadInt64() : r.ReadInt32();
            p.Encode = delegate(List<int> ids, List<int> counts, long c) { return I32(ids[0]); };
            if (count == 1)
                p.ForcedIds = new int[] { 0 };
            return p;
        }

        private Pending BuildAnnounceCard(BinaryReader r)
        {
            r.ReadByte(); // player
            int count = r.ReadByte();
            List<object> opcodes = new List<object>();
            if (count > 0 && Remaining(r) == count * 8L)
                for (int i = 0; i < count; i++)
                    opcodes.Add(r.ReadInt64().ToString()); // decimal strings: they exceed 2^53
            Pending p = New("ANNOUNCE_CARD");
            p.Min = 0;
            p.Max = 0;
            p.NeedCardCode = true;
            p.Extra = D("opcodes", opcodes);
            p.Encode = delegate(List<int> ids, List<int> counts, long code) { return I32((int)code); };
            return p;
        }

        /// <summary>MSG_SORT_CARD and MSG_SORT_CHAIN share one packet layout and one reply (an order of every entry).</summary>
        private Pending BuildSort(BinaryReader r, string type)
        {
            r.ReadByte(); // player
            int count = r.ReadInt32();
            Pending p = New(type);
            long rest = Remaining(r);
            int stride = count > 0 && rest % count == 0 ? (int)(rest / count) : 0;
            for (int i = 0; i < count; i++)
            {
                if (stride < 10)
                    throw new InvalidDataException(type + " entry size " + stride);
                long entry = r.BaseStream.Position;
                int code = r.ReadInt32();
                int con = Local(r.ReadByte());
                int loc = r.ReadByte();
                r.BaseStream.Position = entry + (stride == 13 ? 9 : 6);
                int seq = r.ReadInt32();
                r.BaseStream.Position = entry + stride;
                Add(p, "pick")["card"] = PacketCard(code, con, loc, seq, 0);
            }
            p.Min = count;
            p.Max = count;
            p.Permutation = true;
            p.Encode = delegate(List<int> ids, List<int> counts, long c)
            {
                byte[] bytes = new byte[count];
                for (int j = 0; j < ids.Count; j++)
                    bytes[ids[j]] = (byte)j;
                return bytes;
            };
            if (count <= 1)
            {
                // nothing to order: keep the engine's order (SORT_CHAIN: -1 = no change)
                p.ForcedBytes = type == "SORT_CHAIN" ? I32(-1) : new byte[count];
                p.ForcedIds = count == 1 ? new int[] { 0 } : new int[0];
            }
            return p;
        }

        private Pending RockPaperScissors(bool lobby, BinaryReader r)
        {
            if (!lobby)
                r.ReadByte(); // player
            int hand = Config.GetInt("Hand", 0);
            if (hand < 1 || hand > 3)
                hand = _rand.Next(1, 4);
            Pending p = New("ROCK_PAPER_SCISSORS");
            if (lobby)
            {
                p.Reply = CtosMessage.HandResult;
                p.ForcedBytes = new byte[] { (byte)hand };
            }
            else
                p.ForcedBytes = I32(hand);
            return p;
        }

        private Pending SelectTp()
        {
            Pending p = New("SELECT_TP");
            Add(p, "first");
            Add(p, "second");
            p.Reply = CtosMessage.TpResult;
            p.Encode = delegate(List<int> ids, List<int> counts, long c) { return new byte[] { (byte)(ids[0] == 0 ? 1 : 0) }; };
            return p;
        }

        // ------------------------------------------------------------------------------------------------ events

        /// <summary>Non-decision messages: compact events, codes only where this player may see them.</summary>
        private void OnEvent(GameMessage msg, BinaryReader r)
        {
            switch (msg)
            {
                case GameMessage.UpdateData:
                case GameMessage.UpdateCard:
                    if (Config.GetBool("ArenaDump", false)) // debug: raw state packets, first 600 bytes
                    {
                        byte[] raw = r.ReadBytes((int)Math.Min(600, Remaining(r)));
                        EmitArena("update_dump", "\"msg\":" + ArenaJson.Write(msg.ToString()) + ",\"hex\":" + ArenaJson.Write(BitConverter.ToString(raw).Replace("-", "")));
                    }
                    break;
                case GameMessage.Start:
                    SendEvent("duel_start", D("first", (r.ReadByte() & 0xF) == 0, "deck", DeckPayload()));
                    break;
                case GameMessage.Retry:
                    _guard.OnRetry("msg_retry"); // sends the /events retry itself; the re-sent select gets the default
                    break;
                case GameMessage.Hint:
                    int hintType = r.ReadByte();
                    r.ReadByte(); // player
                    long data = r.ReadInt64();
                    if (hintType == 3) // HINT_SELECTMSG
                        _hint = data;
                    break;
                case GameMessage.Draw:
                    {
                        int player = Local(r.ReadByte());
                        int count = r.ReadInt32();
                        List<object> codes = null;
                        long left = Remaining(r);
                        if (player == 0 && count > 0 && left % count == 0 && left / count >= 4)
                        {
                            codes = new List<object>();
                            int stride = (int)(left / count);
                            for (int i = 0; i < count; i++)
                            {
                                long at = r.BaseStream.Position;
                                codes.Add(r.ReadInt32());
                                r.BaseStream.Position = at + stride;
                            }
                        }
                        SendEvent("draw", D("player", Side(player), "count", count, "codes", codes));
                        break;
                    }
                case GameMessage.NewTurn:
                    SendEvent("new_turn", D("player", Side(Local(r.ReadByte()))), _duel.Turn + 1);
                    break;
                case GameMessage.NewPhase:
                    _hint = 0;
                    {
                        string phaseName = ((DuelPhase)r.ReadInt16()).ToString();
                        SendEvent("phase", D("phase", phaseName));
                        EmitBoard(phaseName, false); // the stock handler has not stored the new phase yet
                        break;
                    }
                case GameMessage.Damage:
                    SendEvent("damage", D("player", Side(Local(r.ReadByte())), "amount", r.ReadInt32()));
                    break;
                case GameMessage.PayLpCost:
                    SendEvent("pay_lp", D("player", Side(Local(r.ReadByte())), "amount", r.ReadInt32()));
                    break;
                case GameMessage.Recover:
                    SendEvent("recover", D("player", Side(Local(r.ReadByte())), "amount", r.ReadInt32()));
                    break;
                case GameMessage.LpUpdate:
                    SendEvent("lp_update", D("player", Side(Local(r.ReadByte())), "lp", r.ReadInt32()));
                    break;
                case GameMessage.Move:
                    {
                        int code = r.ReadInt32();
                        Loc src = ReadLoc(r);
                        Loc to = ReadLoc(r);
                        long reasonBits = Remaining(r) >= 4 ? (uint)r.ReadInt32() : 0;
                        bool visible = src.Con == 0 || to.Con == 0 || PublicToMe(to.Where, to.Pos);
                        SendEvent("move", D("code", visible ? code : 0,
                            "from", D("controller", Side(src.Con), "zone", ZoneOf(src.Where, src.Seq), "sequence", src.Seq),
                            "to", D("controller", Side(to.Con), "zone", ZoneOf(to.Where, to.Seq), "sequence", to.Seq,
                                "position", PosName(to.Pos)),
                            "reason", ReasonNames(reasonBits)));
                        break;
                    }
                case GameMessage.PosChange:
                    {
                        int code = r.ReadInt32();
                        int con = Local(r.ReadByte());
                        int loc = r.ReadByte();
                        int seq = r.ReadSByte();
                        r.ReadSByte(); // previous position
                        int cur = r.ReadSByte();
                        bool visible = con == 0 || (cur & 0x5) != 0;
                        SendEvent("pos_change", D("code", visible ? code : 0, "controller", Side(con),
                            "zone", ZoneOf(loc, seq), "sequence", seq, "position", PosName(cur)));
                        break;
                    }
                case GameMessage.Summoning:
                case GameMessage.SpSummoning:
                case GameMessage.FlipSummoning:
                    {
                        int code = r.ReadInt32();
                        Loc l = ReadLoc(r);
                        string kind = msg == GameMessage.Summoning ? "normal" : msg == GameMessage.SpSummoning ? "special" : "flip";
                        // an opponent's face-down Special Summon stays hidden; a flip summon is public by rule
                        bool shown = l.Con == 0 || msg == GameMessage.FlipSummoning || (l.Pos & 0x5) != 0;
                        SendEvent("summon", D("kind", kind, "code", shown ? code : 0, "controller", Side(l.Con),
                            "zone", ZoneOf(l.Where, l.Seq), "sequence", l.Seq));
                        break;
                    }
                case GameMessage.Chaining:
                    {
                        int code = r.ReadInt32();
                        Loc l = ReadLoc(r);
                        int by = Local(r.ReadByte());
                        // after the triggering player: location(1) sequence(4) description(8, older cores 4) chain count(4).
                        // description = (card code << 20) | string index in this core
                        long? desc = null;
                        int link = ++_chainLink;
                        long rest = Remaining(r);
                        if (rest == 17 || rest == 13)
                        {
                            r.ReadByte();
                            r.ReadInt32();
                            desc = rest == 17 ? r.ReadInt64() : r.ReadUInt32();
                            int count = r.ReadInt32();
                            if (count > 0)
                                link = count;
                        }
                        _chainLink = link;
                        SendEvent("chaining", D("code", code, "controller", Side(l.Con), "zone", ZoneOf(l.Where, l.Seq),
                            "sequence", l.Seq, "chainPlayer", Side(by), "desc", desc, "chainLink", link));
                        break;
                    }
                case GameMessage.ChainSolving:
                    SendEvent("chain_solving", D("chainLink", (int)r.ReadByte()));
                    break;
                case GameMessage.ChainSolved:
                    SendEvent("chain_solved", D("chainLink", (int)r.ReadByte()));
                    break;
                case GameMessage.ChainEnd:
                    SendEvent("chain_end", D());
                    _chainLink = 0;
                    EmitBoard(null, true);
                    break;
                case GameMessage.BecomeTarget:
                    {
                        int count = r.ReadInt32();
                        List<object> targets = new List<object>();
                        for (int i = 0; i < count && Remaining(r) >= 10; i++)
                        {
                            Loc t = ReadLoc(r);
                            ClientCard known = Lookup(t.Con, t.Where, t.Seq);
                            string zone = ZoneOf(t.Where, t.Seq);
                            bool shown = known != null && (t.Con == 0 || zone == "grave" || (IsFieldZone(zone) && known.IsFaceup()));
                            targets.Add(D("controller", Side(t.Con), "zone", zone, "sequence", t.Seq, "code", shown ? known.Id : 0));
                        }
                        SendEvent("target", D("targets", targets, "chainLink", _chainLink > 0 ? (object)_chainLink : null));
                        break;
                    }
                case GameMessage.ConfirmCards:
                    {
                        // player(1) [skip_panel(1) in newer cores] count(4), then code(4) controller(1) location(1) sequence(4) each
                        int to = Local(r.ReadByte());
                        long rest = Remaining(r);
                        if (rest % 10 == 5)
                            r.ReadByte();
                        int count = r.ReadInt32();
                        List<object> cards = new List<object>();
                        for (int i = 0; i < count && Remaining(r) >= 10; i++)
                        {
                            int code = r.ReadInt32();
                            int con = Local(r.ReadByte());
                            int where = r.ReadByte();
                            int seq = r.ReadInt32();
                            if ((where & 0x7f) == 0x01)
                                continue; // a private look at a deck is not a public reveal
                            cards.Add(D("code", code, "controller", Side(con), "zone", ZoneOf(where, seq), "sequence", seq));
                        }
                        if (cards.Count > 0)
                            SendEvent("confirm", D("to", Side(to), "cards", cards));
                        break;
                    }
                case GameMessage.Summoned:
                case GameMessage.SpSummoned:
                case GameMessage.FlipSummoned:
                    EmitBoard(null, false);
                    break;
                case GameMessage.Attack:
                    {
                        Loc a = ReadLoc(r);
                        Loc d = ReadLoc(r);
                        Dictionary<string, object> attacker = D("controller", Side(a.Con), "zone", ZoneOf(a.Where, a.Seq),
                            "sequence", a.Seq, "code", KnownFaceUpCode(a));
                        Dictionary<string, object> target = d.Where == 0 ? null : D("controller", Side(d.Con),
                            "zone", ZoneOf(d.Where, d.Seq), "sequence", d.Seq, "code", KnownFaceUpCode(d));
                        SendEvent("attack", D("attacker", attacker, "target", target, "direct", d.Where == 0));
                        break;
                    }
                case GameMessage.Win:
                    {
                        int player = r.ReadByte();
                        int reason = r.ReadByte();
                        string winner = player == 2 ? "draw" : Local(player) == 0 ? "self" : "opponent";
                        SendEvent("win", D("winner", winner, "reason", reason));
                        SendEvent("duel_end", D("winner", winner, "reason", reason, "fallbacks", ArenaGuard.Fallbacks));
                        _guard.EndDuel();
                        _finished++;
                        _seq = 0;
                        _hint = 0;
                        _chainLink = 0;
                        _brain.Flush(2000);
                        break;
                    }
            }
        }

        /// <summary>Board snapshot for the spectator: this bot's own DuelState (same masking as a decision snapshot).</summary>
        private void EmitBoard(string phase, bool chainClosed)
        {
            Dictionary<string, object> state = BuildState();
            if (phase != null && _duel.Turn != 0)
                state["phase"] = phase;
            if (chainClosed)
                state["chain"] = new List<object>(); // the stock chain-end handler clears it after this hook
            SendEvent("board", D("state", state));
        }

        private static List<object> ReasonNames(long bits)
        {
            // REASON_* values of the engine (ocgcore common.h)
            long[] masks = { 0x80, 0x40, 0x1, 0x20, 0x2, 0x4000, 0x1000000, 0x8, 0x10 | 0x800, 0x400, 0x20000 };
            string[] names = { "cost", "effect", "destroy", "battle", "release", "discard", "replace", "material", "summon", "rule", "return" };
            List<object> list = new List<object>();
            for (int i = 0; i < masks.Length; i++)
                if ((bits & masks[i]) != 0)
                    list.Add(names[i]);
            return list;
        }

        private int KnownFaceUpCode(Loc l)
        {
            ClientCard c = Lookup(l.Con, l.Where, l.Seq);
            return c != null && (l.Con == 0 || c.IsFaceup()) ? c.Id : 0;
        }

        private void SendEvent(string type, Dictionary<string, object> data)
        {
            SendEvent(type, data, _duel.Turn);
        }

        private void SendEvent(string type, Dictionary<string, object> data, int turn)
        {
            _brain.Event(D("matchId", _matchId, "duel", CurrentDuel, "playerId", _playerId, "type", type,
                "turn", turn, "data", data));
        }

        private void EmitDecision(Pending p, string source)
        {
            EmitArena("decision", "\"duel\":" + CurrentDuel + ",\"seq\":" + p.Seq + ",\"type\":" + ArenaJson.Write(p.Type)
                + ",\"source\":" + ArenaJson.Write(source));
        }

        private static void EmitArena(string evt, string fields)
        {
            Console.WriteLine("ARENA {\"event\":\"" + evt + "\"" + (fields != null ? "," + fields : "") + "}");
            Console.Out.Flush();
        }

        // ------------------------------------------------------------------------------------------------ state

        private Dictionary<string, object> BuildState()
        {
            ClientField me = _duel.Fields[0];
            ClientField opp = _duel.Fields[1];
            if (me == null || opp == null || me.Hand == null || opp.Hand == null)
                return EmptyState();
            Dictionary<string, object> self = Side(me, 0, true);
            self["hand"] = Refs(me.Hand, 0, "hand", true);
            self["extraDeck"] = Refs(me.ExtraDeck, 0, "extra", true);
            Dictionary<string, object> other = Side(opp, 1, false);
            other["handCount"] = opp.Hand.Count; // count only
            other["extraDeckCount"] = opp.ExtraDeck.Count;
            List<object> faceUp = new List<object>();
            for (int i = 0; i < opp.ExtraDeck.Count; i++)
                if (opp.ExtraDeck[i] != null && opp.ExtraDeck[i].IsFaceup() && opp.ExtraDeck[i].Id != 0)
                    faceUp.Add(ClientRef(opp.ExtraDeck[i], 1, "extra", i, false));
            other["extraDeckFaceUp"] = faceUp;
            List<object> chain = new List<object>();
            if (_duel.CurrentChain != null)
                foreach (ClientCard c in _duel.CurrentChain)
                    if (c != null)
                        chain.Add(D("card", ClientRef(c, c.Controller == 0 ? 0 : 1, ZoneOf((int)c.Location, c.Sequence), c.Sequence, c.Controller == 0), "desc", 0));
            return D("turn", _duel.Turn, "phase", _duel.Turn == 0 ? "none" : _duel.Phase.ToString(),
                "turnPlayer", _duel.Player == 0 ? "self" : "opponent",
                "lp", D("self", me.LifePoints, "opponent", opp.LifePoints),
                "self", self, "opponent", other, "chain", chain);
        }

        private Dictionary<string, object> EmptyState()
        {
            Dictionary<string, object> self = D("monsterZones", new List<object>(), "spellTrapZones", new List<object>(),
                "graveyard", new List<object>(), "banished", new List<object>(), "deckCount", 0,
                "hand", new List<object>(), "extraDeck", new List<object>());
            Dictionary<string, object> other = D("monsterZones", new List<object>(), "spellTrapZones", new List<object>(),
                "graveyard", new List<object>(), "banished", new List<object>(), "deckCount", 0,
                "handCount", 0, "extraDeckCount", 0, "extraDeckFaceUp", new List<object>());
            return D("turn", 0, "phase", "none", "turnPlayer", "self", "lp", D("self", 0, "opponent", 0),
                "self", self, "opponent", other, "chain", new List<object>());
        }

        private Dictionary<string, object> Side(ClientField f, int con, bool mine)
        {
            List<object> monsters = new List<object>();
            for (int i = 0; i < f.MonsterZone.Length; i++)
                monsters.Add(f.MonsterZone[i] == null ? null : FieldCard(f.MonsterZone[i], con, "monster", i, mine));
            List<object> spells = new List<object>();
            for (int i = 0; i < f.SpellZone.Length; i++)
                spells.Add(f.SpellZone[i] == null ? null : FieldCard(f.SpellZone[i], con, ZoneOf((int)CardLocation.SpellZone, i), i, mine));
            return D("monsterZones", monsters, "spellTrapZones", spells,
                "graveyard", Refs(f.Graveyard, con, "grave", mine),
                "banished", Refs(f.Banished, con, "banished", mine),
                "deckCount", f.Deck.Count); // never the contents or order
        }

        private List<object> Refs(IList<ClientCard> cards, int con, string zone, bool mine)
        {
            List<object> list = new List<object>();
            for (int i = 0; i < cards.Count; i++)
                if (cards[i] != null)
                    list.Add(ClientRef(cards[i], con, zone, i, mine));
            return list;
        }

        private Dictionary<string, object> ClientRef(ClientCard c, int con, string zone, int seq, bool mine)
        {
            bool visible = mine || (zone == "grave" || zone == "overlay" ? true : zone == "hand" || zone == "deck" ? false : c.IsFaceup());
            return D("code", visible ? c.Id : 0, "controller", con == 0 ? "self" : "opponent", "zone", zone, "sequence", seq,
                "position", IsFieldZone(zone) ? PosName(c.Position) : null);
        }

        private Dictionary<string, object> FieldCard(ClientCard c, int con, string zone, int seq, bool mine)
        {
            Dictionary<string, object> d = ClientRef(c, con, zone, seq, mine);
            bool visible = mine || c.IsFaceup();
            if (visible && zone == "monster")
            {
                d["attack"] = c.Attack;
                d["defense"] = c.Defense;
                d["level"] = c.Level != 0 ? c.Level : c.Rank != 0 ? c.Rank : c.LinkCount;
            }
            if (visible && c.Overlays != null && c.Overlays.Count > 0)
                d["overlays"] = new List<int>(c.Overlays);
            return d;
        }

        // --------------------------------------------------------------------------------------------- helpers

        private int Local(int player)
        {
            return _duel.IsFirst ? player : 1 - player;
        }

        private static string Side(int local)
        {
            return local == 0 ? "self" : "opponent";
        }

        private Loc ReadLoc(BinaryReader r)
        {
            Loc l = new Loc();
            l.Con = Local(r.ReadByte());
            l.Where = r.ReadByte();
            l.Seq = r.ReadInt32();
            l.Pos = r.ReadInt32();
            return l;
        }

        private static long Remaining(BinaryReader r)
        {
            return r.BaseStream.Length - r.BaseStream.Position;
        }

        private ClientCard Lookup(int con, int loc, int seq)
        {
            try
            {
                if ((loc & 0x80) != 0 || seq < 0)
                    return null;
                return _duel.GetCard(con, (CardLocation)loc, seq);
            }
            catch (Exception)
            {
                return null;
            }
        }

        /// <summary>Card of a packet entry as the brain sees it (masked like the snapshot).</summary>
        private Dictionary<string, object> PacketCard(int code, int con, int loc, int seq, int pos)
        {
            string zone = ZoneOf(loc, seq);
            if (IsFieldZone(zone) && (pos == 0 || (con == 0 && code == 0)))
            {
                ClientCard known = Lookup(con, loc, seq); // display data only, never used to build a reply
                if (known != null)
                {
                    if (pos == 0) pos = known.Position;
                    if (con == 0 && code == 0) code = known.Id;
                }
            }
            // Opponent entries keep the packet's own code where it has one (a revealed card: Trap Dustshoot, an excavated
            // card). Selection lists send 0 for every opponent card, even public ones (Monster Reborn targets in their
            // graveyard, attack targets), so a 0 is filled from the tracked field when that place is public to this
            // player: graveyard, or face-up on the field / banished. Hand, deck and face-down cards stay 0.
            if (con != 0 && code == 0)
            {
                ClientCard known = Lookup(con, loc, seq); // display data only, never used to build a reply
                if (known != null && known.Id > 0 && PublicToMe(loc, known.Position))
                    code = known.Id;
            }
            // The board snapshot (ClientRef) keeps masking by itself.
            return D("code", code, "controller", con == 0 ? "self" : "opponent", "zone", zone, "sequence", seq,
                "position", IsFieldZone(zone) ? PosName(pos) : null);
        }

        /// <summary>Can this player see the identity of an opponent card there?</summary>
        private static bool PublicToMe(int loc, int pos)
        {
            if ((loc & 0x80) != 0)
                return true; // xyz material
            int where = loc & 0x7f;
            if (where == 0x10)
                return true; // graveyard
            if (where == 0x01 || where == 0x02)
                return false; // deck, hand
            return (pos & 0x5) != 0; // face-up
        }

        private static bool IsFieldZone(string zone)
        {
            return zone == "monster" || zone == "spell" || zone == "fzone" || zone == "pzone";
        }

        private static string ZoneOf(int loc, int seq)
        {
            if ((loc & 0x80) != 0) return "overlay";
            switch (loc & 0x7f)
            {
                case 0x01: return "deck";
                case 0x02: return "hand";
                case 0x04: return "monster";
                case 0x08: return seq == 5 ? "fzone" : seq >= 6 ? "pzone" : "spell";
                case 0x10: return "grave";
                case 0x20: return "banished";
                case 0x40: return "extra";
                default: return "deck";
            }
        }

        private static string PosName(int pos)
        {
            if ((pos & 0x1) != 0) return "face-up attack";
            if ((pos & 0x2) != 0) return "face-down attack";
            if ((pos & 0x4) != 0) return "face-up defense";
            if ((pos & 0x8) != 0) return "face-down defense";
            return null;
        }

        private static byte[] I32(params int[] values)
        {
            byte[] bytes = new byte[values.Length * 4];
            for (int i = 0; i < values.Length; i++)
                Array.Copy(BitConverter.GetBytes(values[i]), 0, bytes, i * 4, 4);
            return bytes;
        }

        /// <summary>Called by GameBehavior once this bot's deck is loaded (the deck it registers with the server).</summary>
        public void SetDeck(Deck deck)
        {
            _deck = deck;
        }

        /// <summary>This player's own deck as card codes ({main, extra, side}); null (omitted) when unknown. Never the opponent's.</summary>
        private Dictionary<string, object> DeckPayload()
        {
            if (_deck == null)
                return null;
            return D("main", new List<int>(_deck.Cards), "extra", new List<int>(_deck.ExtraCards), "side", new List<int>(_deck.SideCards));
        }

        /// <summary>Dictionary from alternating key/value arguments; null values are left out.</summary>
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
