using System;
using System.Globalization;
using System.IO;
using System.Text;
using YGOSharp.Network.Enums;
using YGOSharp.Network.Utils;
using YGOSharp.OCGWrapper.Enums;

namespace WindBot.Game
{
    /// <summary>
    /// ygo-llm-arena add-on: lets a bot create or join a room on Multirole, which looks rooms up by numeric id
    /// (stock WindBot always sends id 0 and never creates a room). Active only when the "Room" argument is given;
    /// without it WindBot behaves exactly as upstream.
    ///
    /// Arguments (key=value, case-insensitive like every WindBot argument):
    ///   Room=create|join     create: this bot hosts (and starts the duel once both are ready); join: needs RoomId
    ///   RoomId=n             join only: id from the lobby listing (http://host:7922/, field "roomid")
    ///   Notes=text           create only: room notes, the runner puts the match id here to find the room
    ///   HostInfo=pass        room password (both bots), empty by default
    ///   Version=n            client|core version, default 720937 = 41.0 / core 11.0 (Multirole's SERVER_VERSION)
    ///   BestOf=n             default 1; a best-of-1 room is not rematched, the bot answers "no" and exits
    ///   BanlistFile=path     .lflist.conf; the room uses its first list (hash computed like Multirole). Default none
    ///   Allowed=n            0 OCG, 1 TCG, 2 OCG+TCG (default), 3 with prerelease, 4 any
    ///   NoCheck=bool         skip deck validation, default false
    ///   TimeLimit=s          turn timer in seconds, 0 = none (default)
    ///   StartLp=n, StartHand=n, DrawCount=n   defaults 8000, 5, 1
    ///   DuelFlags=n          low duel flags, default Master Rule 5 (0x2E800)
    ///   ArenaDump=bool       debug: print the create packet and every non-game packet id received
    ///
    /// Events go to stdout as one line each: ARENA {"event":...}. Exit code: 0 match finished normally,
    /// 2 join/version/deck error, 3 connection closed before the match ended.
    /// </summary>
    public static class ArenaRoom
    {
        private const uint SERVER_HANDSHAKE = 4043399681u;
        private const int DEFAULT_VERSION = 41 | 0 << 8 | 11 << 16;
        private const uint DUEL_MODE_MR5 = 0x800 | 0x2000 | 0x4000 | 0x8000 | 0x20000;
        private const uint BANLIST_HASH_MAGIC = 0x7DFCEE6A;
        private const int CREATE_GAME_SIZE = 348;

        private static bool? _enabled;
        private static bool _isFirst;
        private static int _duels;
        private static int _turn;

        public static bool Enabled
        {
            get
            {
                if (_enabled == null)
                    _enabled = !string.IsNullOrEmpty(Config.GetString("Room"));
                return _enabled.Value;
            }
        }

        /// <summary>Replaces GameClient.OnConnected's join packet. Returns false when the add-on is off.</summary>
        public static bool OnConnected(GameClient client)
        {
            if (!Enabled)
                return false;
            Environment.ExitCode = 3;

            BinaryWriter info = GamePacketFactory.Create(CtosMessage.PlayerInfo);
            info.WriteUnicode(client.Username, 20);
            client.Connection.Send(info);

            // Config caches GetInt results incl. defaults, and Program already read Version with upstream's 38.1/8,
            // so only an explicit argument may override the Multirole default.
            int version = Config.GetString("Version") != null ? Config.GetInt("Version") : DEFAULT_VERSION;
            string pass = Config.GetString("HostInfo", "");
            string mode = Config.GetString("Room").ToLowerInvariant();

            if (mode == "create")
            {
                client.Connection.Send(BuildCreateGame(client.Username, pass, version));
                Emit("create_sent", "\"notes\":" + Json(Config.GetString("Notes", "")));
            }
            else if (mode == "join")
            {
                uint roomId = (uint)Config.GetInt("RoomId", 0);
                if (roomId == 0)
                {
                    Emit("error", "\"reason\":\"RoomId missing\"");
                    Environment.ExitCode = 2;
                    client.Connection.Close();
                    return true;
                }
                BinaryWriter join = GamePacketFactory.Create(CtosMessage.JoinGame);
                join.Write((short)version);         // version2, unused by Multirole
                join.Write((short)0);               // alignment
                join.Write(roomId);                 // id: Multirole's Lobby::GetRoomById
                join.WriteUnicode(pass, 20);
                join.Write(version);                // ClientVersion, checked against SERVER_VERSION
                client.Connection.Send(join);
                Emit("join_sent", "\"roomId\":" + roomId);
            }
            else
            {
                Emit("error", "\"reason\":" + Json("Room must be create or join, got " + mode));
                Environment.ExitCode = 2;
                client.Connection.Close();
            }
            return true;
        }

        /// <summary>
        /// Sees every server packet before GameBehavior. Returns true only when the add-on answered it itself
        /// (rematch question); otherwise the stream is rewound and upstream handling runs unchanged.
        /// </summary>
        public static bool OnPacket(GameClient client, BinaryReader reader)
        {
            if (!Enabled)
                return false;
            Stream stream = reader.BaseStream;
            long start = stream.Position;
            try
            {
                StocMessage id = (StocMessage)reader.ReadByte();
                if (Config.GetBool("ArenaDump", false) && id != StocMessage.GameMsg)
                    Emit("rx", "\"stoc\":" + Json(id.ToString()) + ",\"len\":" + (stream.Length - start));
                switch (id)
                {
                    case StocMessage.Rematch:
                        // Best-of-1 rooms ask after every duel; upstream always says yes, which never ends.
                        BinaryWriter no = GamePacketFactory.Create(CtosMessage.RematchResponse);
                        no.Write((byte)0);
                        client.Connection.Send(no);
                        Emit("rematch_declined", null);
                        return true;
                    case StocMessage.JoinGame:
                        Emit("joined", null);
                        break;
                    case StocMessage.DuelEnd:
                        Environment.ExitCode = 0;
                        Emit("match_end", "\"duels\":" + _duels);
                        break;
                    case StocMessage.ErrorMsg:
                        int type = reader.ReadByte();
                        reader.ReadBytes(3);
                        uint code = reader.ReadUInt32();
                        Environment.ExitCode = 2;
                        Emit("error", "\"type\":" + type + ",\"code\":" + code
                            + ",\"reason\":" + Json(ErrorName(type)));
                        break;
                    case StocMessage.GameMsg:
                        GameMessage msg = (GameMessage)reader.ReadByte();
                        if (msg == GameMessage.Start)
                        {
                            _isFirst = (reader.ReadByte() & 0xF) == 0;
                            Emit("duel_start", "\"duel\":" + (_duels + 1) + ",\"first\":" + (_isFirst ? "true" : "false"));
                        }
                        else if (msg == GameMessage.Retry)
                        {
                            // engine rejected the last answer and asks again; upstream only logs this in Debug builds
                            Emit("retry", "\"duel\":" + (_duels + 1) + ",\"turn\":" + _turn);
                        }
                        else if (msg == GameMessage.NewTurn)
                        {
                            // heartbeat for the runner's stall watchdog
                            _turn++;
                            Emit("turn", "\"duel\":" + (_duels + 1) + ",\"turn\":" + _turn);
                        }
                        else if (msg == GameMessage.Win)
                        {
                            int player = reader.ReadByte();
                            int reason = reader.ReadByte();
                            int local = player == 2 ? 2 : (_isFirst ? player : 1 - player);
                            _duels++;
                            _turn = 0;
                            // Multirole WIN_REASON_*: 5 = wrong response (bot answered illegally), 6 = engine crashed
                            string failure = reason == 5 ? "wrong_response" : reason == 6 ? "engine_crash" : null;
                            Emit("duel_end", "\"duel\":" + _duels + ",\"result\":"
                                + Json(local == 2 ? "draw" : local == 0 ? "win" : "lose") + ",\"reason\":" + reason
                                + (failure != null ? ",\"failure\":" + Json(failure) : "")
                                + (ArenaGuard.Active ? ",\"fallbacks\":" + ArenaGuard.Fallbacks : "")); // see ArenaGuard
                        }
                        break;
                }
            }
            catch (EndOfStreamException)
            {
                // short packet: leave it to upstream
            }
            stream.Position = start;
            return false;
        }

        private static BinaryWriter BuildCreateGame(string name, string pass, int version)
        {
            BinaryWriter w = GamePacketFactory.Create(CtosMessage.CreateGame);
            long bodyStart = w.BaseStream.Position;

            // HostInfo, 68 bytes, natural alignment (Multirole YGOPro/MsgCommon.hpp)
            w.Write(BanlistHash(Config.GetString("BanlistFile")));      // 0  banlistHash
            w.Write((byte)Config.GetInt("Allowed", 2));                 // 4  allowed
            w.Write((byte)0);                                           // 5  mode (unused)
            w.Write((byte)5);                                           // 6  duelRule (unused)
            w.Write((byte)(Config.GetBool("NoCheck", false) ? 1 : 0));  // 7  dontCheckDeckContent
            w.Write((byte)0);                                           // 8  dontShuffleDeck
            w.Write(new byte[3]);                                       // 9  padding
            w.Write((uint)Config.GetInt("StartLp", 8000));              // 12 startingLP
            w.Write((byte)Config.GetInt("StartHand", 5));               // 16 startingDrawCount
            w.Write((byte)Config.GetInt("DrawCount", 1));               // 17 drawCountPerTurn
            w.Write((ushort)Config.GetInt("TimeLimit", 0));             // 18 timeLimitInSeconds, 0 = none
            w.Write((uint)0);                                           // 20 duelFlagsHigh
            w.Write(SERVER_HANDSHAKE);                                  // 24 handshake
            w.Write(version);                                           // 28 ClientVersion (4 bytes)
            w.Write(1);                                                 // 32 t0Count
            w.Write(1);                                                 // 36 t1Count
            w.Write(Config.GetInt("BestOf", 1));                        // 40 bestOf
            w.Write((uint)Config.GetInt("DuelFlags", (int)DUEL_MODE_MR5)); // 44 duelFlagsLow
            w.Write(0);                                                 // 48 forb
            w.Write((ushort)0);                                         // 52 extraRules
            w.Write((ushort)40); w.Write((ushort)60);                   // 54 main min/max
            w.Write((ushort)0); w.Write((ushort)15);                    // 58 extra min/max
            w.Write((ushort)0); w.Write((ushort)15);                    // 62 side min/max
            w.Write((ushort)0);                                         // 66 padding

            w.WriteUnicode(name, 20);                                   // 68  name
            w.WriteUnicode(pass, 20);                                   // 108 pass
            byte[] notes = new byte[200];                               // 148 notes, NUL-terminated
            byte[] text = Encoding.UTF8.GetBytes(Config.GetString("Notes", ""));
            Array.Copy(text, notes, Math.Min(text.Length, notes.Length - 1));
            w.Write(notes);

            long size = w.BaseStream.Position - bodyStart;
            if (size != CREATE_GAME_SIZE)
                throw new InvalidOperationException("CreateGame body is " + size + " bytes, Multirole expects " + CREATE_GAME_SIZE);
            if (Config.GetBool("ArenaDump", false))
                Emit("create_bytes", "\"hex\":" + Json(BitConverter.ToString(((MemoryStream)w.BaseStream).ToArray(), 0, 70).Replace("-", "")));
            return w;
        }

        /// <summary>Hash of the first list in an .lflist.conf, same algorithm as Multirole's BanlistParser.</summary>
        public static uint BanlistHash(string path)
        {
            if (string.IsNullOrEmpty(path))
                return 0;
            uint hash = BANLIST_HASH_MAGIC;
            bool started = false;
            foreach (string raw in File.ReadAllLines(path))
            {
                string line = raw.TrimEnd('\r');
                if (line.Length == 0)
                    continue;
                if (line[0] == '!')
                {
                    if (started)
                        break;
                    started = true;
                    continue;
                }
                if (line[0] < '0' || line[0] > '9')
                    continue;
                int sep = line.IndexOf(' ');
                if (sep < 0)
                    continue;
                uint code = uint.Parse(line.Substring(0, sep), CultureInfo.InvariantCulture);
                string rest = line.Substring(sep).TrimStart();
                int end = 0;
                while (end < rest.Length && (char.IsDigit(rest[end]) || rest[end] == '-'))
                    end++;
                int count = int.Parse(rest.Substring(0, end), CultureInfo.InvariantCulture);
                hash = hash ^ ((code << 18) | (code >> 14)) ^ ((code << (27 + count)) | (code >> (5 - count)));
            }
            return hash == BANLIST_HASH_MAGIC ? 0 : hash;
        }

        private static string ErrorName(int type)
        {
            switch (type)
            {
                case 1: return "join error (room not found or wrong password)";
                case 2: return "deck error";
                case 3: return "side error";
                case 4: return "version mismatch";
                default: return "unknown";
            }
        }

        private static void Emit(string evt, string fields)
        {
            Console.WriteLine("ARENA {\"event\":\"" + evt + "\"" + (fields != null ? "," + fields : "") + "}");
            Console.Out.Flush();
        }

        private static string Json(string s)
        {
            StringBuilder b = new StringBuilder("\"");
            foreach (char c in s)
            {
                if (c == '"' || c == '\\') b.Append('\\').Append(c);
                else if (c < 0x20) b.AppendFormat("\\u{0:x4}", (int)c);
                else b.Append(c);
            }
            return b.Append('"').ToString();
        }
    }
}
