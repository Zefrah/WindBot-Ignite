using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Text;

namespace WindBot.Game
{
    /// <summary>
    /// ygo-llm-arena: the model sides between duels. Called from GameBehavior.OnChangeSide before the deck is written.
    ///
    /// In brain mode (BrainUrl set) the registered main/extra/side lists are POSTed to {BrainUrl}/lab/side
    /// {matchId, playerId, duelNo, main[], extra[], side[]} (codes, one per copy; duelNo = the coming duel). The answer
    /// {main, extra, side, source, out, in, reason} is applied to the Deck in place only when it is a valid split of the
    /// registered cards (same multiset over main+extra+side, main 40-60, extra at most 15, side at most 15); on any
    /// error, timeout or invalid answer the registered list stays and the event source is "fallback".
    /// Without BrainUrl (stock bot) nothing is sent and the list is reported unchanged, as before.
    ///
    /// The duel number is counted here (LlmGameAI does not expose it): the first side phase of a match is before duel
    /// 2, the next before duel 3. MatchId (default Notes) and PlayerId (default Name) are read like LlmGameAI does.
    /// ARENA {"event":"side","main":[...],"extra":[...],"side":[...],"source":"model|forced|fallback"[,"out","in","reason"]}.
    /// </summary>
    public static class ArenaSide
    {
        // The brain's own model timeout is 120 s (SIDE_TIMEOUT_MS); wait a bit longer for its answer.
        private const int TIMEOUT_MS = 150000;
        private static int _sided; // side phases seen in this process (one process = one bot = one match)

        /// <summary>Sides the deck through the brain when it is on, then reports the list that will be submitted.</summary>
        public static void Apply(Deck deck)
        {
            if (deck == null)
                return;
            _sided++;
            string url = Config.GetString("BrainUrl");
            if (string.IsNullOrEmpty(url))
            {
                ArenaDeck.Sided(deck); // stock bot: unchanged list, unchanged event
                return;
            }
            string source = "fallback";
            string extra = "";
            try
            {
                string name = Config.GetString("Name", "WindBot");
                Dictionary<string, object> request = new Dictionary<string, object>();
                request["matchId"] = Config.GetString("MatchId", Config.GetString("Notes", ""));
                request["playerId"] = Config.GetString("PlayerId", name);
                request["duelNo"] = _sided + 1;
                request["main"] = new List<int>(deck.Cards);
                request["extra"] = new List<int>(deck.ExtraCards);
                request["side"] = new List<int>(deck.SideCards);
                string text = Post(url, ArenaJson.Write(request));
                Dictionary<string, object> answer = ArenaJson.Parse(text) as Dictionary<string, object>;
                if (answer == null)
                    throw new FormatException("answer is not a JSON object");
                List<int> main = Codes(answer, "main");
                List<int> ext = Codes(answer, "extra");
                List<int> side = Codes(answer, "side");
                string invalid = Validate(deck, main, ext, side);
                if (invalid != null)
                    throw new FormatException(invalid);
                Replace(deck.Cards, main);
                Replace(deck.ExtraCards, ext);
                Replace(deck.SideCards, side);
                string src = answer.ContainsKey("source") ? answer["source"] as string : null;
                source = src == "model" || src == "forced" || src == "fallback" ? src : "model";
                extra = ",\"out\":" + ArenaJson.Write(Get(answer, "out")) + ",\"in\":" + ArenaJson.Write(Get(answer, "in"))
                    + ",\"reason\":" + ArenaJson.Write(Get(answer, "reason"));
            }
            catch (Exception ex)
            {
                source = "fallback";
                extra = ",\"error\":" + ArenaJson.Write(ex.GetType().Name + ": " + ex.Message);
            }
            Emit(deck, source, extra);
        }

        private static object Get(Dictionary<string, object> answer, string key)
        {
            object v;
            return answer.TryGetValue(key, out v) ? v : null;
        }

        private static List<int> Codes(Dictionary<string, object> answer, string key)
        {
            List<object> raw = Get(answer, key) as List<object>;
            if (raw == null)
                throw new FormatException(key + " missing");
            List<int> codes = new List<int>();
            foreach (object item in raw)
            {
                if (!(item is double))
                    throw new FormatException(key + " has a non-number");
                double d = (double)item;
                if (d != Math.Floor(d) || d < 0 || d > int.MaxValue)
                    throw new FormatException(key + " has a bad code");
                codes.Add((int)d);
            }
            return codes;
        }

        /// <summary>Error text, or null when main+extra+side is the registered multiset and the sizes are legal.</summary>
        private static string Validate(Deck deck, List<int> main, List<int> extra, List<int> side)
        {
            if (main.Count < 40 || main.Count > 60)
                return "main size " + main.Count;
            if (extra.Count > 15)
                return "extra size " + extra.Count;
            if (side.Count > 15)
                return "side size " + side.Count;
            Dictionary<int, int> count = new Dictionary<int, int>();
            Tally(count, deck.Cards, 1);
            Tally(count, deck.ExtraCards, 1);
            Tally(count, deck.SideCards, 1);
            Tally(count, main, -1);
            Tally(count, extra, -1);
            Tally(count, side, -1);
            foreach (KeyValuePair<int, int> pair in count)
                if (pair.Value != 0)
                    return "cards differ from the registered deck (code " + pair.Key + ")";
            return null;
        }

        private static void Tally(Dictionary<int, int> count, IEnumerable<int> codes, int step)
        {
            foreach (int code in codes)
            {
                int n;
                count.TryGetValue(code, out n);
                count[code] = n + step;
            }
        }

        private static void Replace(IList<int> target, List<int> codes)
        {
            target.Clear();
            foreach (int code in codes)
                target.Add(code);
        }

        private static string Post(string brainUrl, string body)
        {
            // Mono resolves "localhost" to ::1 first and can stall on it (same as BrainClient)
            string url = brainUrl.TrimEnd('/').Replace("//localhost", "//127.0.0.1") + "/lab/side";
            HttpWebRequest request = (HttpWebRequest)WebRequest.Create(url);
            request.Method = "POST";
            request.ContentType = "application/json";
            request.Timeout = TIMEOUT_MS;
            request.ReadWriteTimeout = TIMEOUT_MS;
            request.Proxy = null;
            request.KeepAlive = false;
            byte[] bytes = new UTF8Encoding(false).GetBytes(body);
            request.ContentLength = bytes.Length;
            using (Stream stream = request.GetRequestStream())
                stream.Write(bytes, 0, bytes.Length);
            using (HttpWebResponse response = (HttpWebResponse)request.GetResponse())
            using (StreamReader reader = new StreamReader(response.GetResponseStream(), Encoding.UTF8))
                return reader.ReadToEnd();
        }

        private static void Emit(Deck deck, string source, string extra)
        {
            Console.WriteLine("ARENA {\"event\":\"side\",\"main\":" + ArenaJson.Write(new List<int>(deck.Cards))
                + ",\"extra\":" + ArenaJson.Write(new List<int>(deck.ExtraCards))
                + ",\"side\":" + ArenaJson.Write(new List<int>(deck.SideCards))
                + ",\"source\":" + ArenaJson.Write(source) + extra + "}");
            Console.Out.Flush();
        }
    }
}
