using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Text;
using System.Threading;

namespace WindBot.Game
{
    /// <summary>The brain did not give a usable answer (transport failure after its retry, source fallback, invalid answer).</summary>
    public class BrainUnavailableException : Exception
    {
        public BrainUnavailableException(string message) : base(message) { }
        public BrainUnavailableException(string message, Exception inner) : base(message, inner) { }
    }

    /// <summary>
    /// ygo-llm-arena add-on: HTTP client for the brain (see LlmGameAI). Plain HttpWebRequest, JSON through the small
    /// ArenaJson helper below (no NuGet, works on the Mono / .NET 4.0 build).
    ///
    ///   POST {BrainUrl}/decide   synchronous, BrainTimeout seconds (default 180) for all attempts together
    ///   POST {BrainUrl}/events   queued, sent by a background thread, short timeout, failures are dropped
    ///
    /// Arguments: BrainUrl (the add-on is off when empty), BrainTimeout (seconds, default 180).
    /// </summary>
    public class BrainClient
    {
        private const int EVENT_TIMEOUT_MS = 3000;
        private const int EVENT_QUEUE_MAX = 20000;

        private readonly string _base;
        private readonly int _decideTimeoutMs;
        private readonly Queue<string> _queue = new Queue<string>();
        private readonly object _lock = new object();
        private Thread _worker;
        private int _inFlight;
        private int _eventErrors;

        public BrainClient(string url, int timeoutSeconds)
        {
            // Mono resolves "localhost" to ::1 first and can stall on it; the brain listens on both stacks.
            _base = url.TrimEnd('/').Replace("//localhost", "//127.0.0.1");
            _decideTimeoutMs = Math.Max(1, timeoutSeconds) * 1000;
            ServicePointManager.Expect100Continue = false;
        }

        /// <summary>
        /// Sends the request and returns the parsed answer once validate (error text or null) accepts it.
        /// Retries only on transport errors (connection failure, timeout, HTTP 5xx); all attempts share ONE
        /// BrainTimeout budget. A brain answer with source "fallback" (the brain itself found no valid answer), bad
        /// JSON or an answer the bot's validator rejects is final: BrainUnavailableException at once, so the caller
        /// answers with the structural default without asking again.
        /// Pending events are flushed first so the brain sees them before the decision they led to.
        /// </summary>
        public Dictionary<string, object> Decide(Dictionary<string, object> request, Func<Dictionary<string, object>, string> validate)
        {
            Flush(2000);
            string body = ArenaJson.Write(request);
            DateTime deadline = DateTime.UtcNow.AddMilliseconds(_decideTimeoutMs);
            string error = "no attempt";
            for (int attempt = 0; attempt < 2; attempt++)
            {
                int left = (int)(deadline - DateTime.UtcNow).TotalMilliseconds;
                if (left <= 0)
                    break;
                string text;
                try
                {
                    text = Post("/decide", body, left);
                }
                catch (Exception ex)
                {
                    error = ex.GetType().Name + ": " + ex.Message;
                    if (!IsTransportError(ex))
                        throw new BrainUnavailableException(error, ex);
                    if (attempt == 0)
                        Thread.Sleep(Math.Max(0, Math.Min(300, (int)(deadline - DateTime.UtcNow).TotalMilliseconds)));
                    continue;
                }
                Dictionary<string, object> answer;
                try
                {
                    answer = ArenaJson.Parse(text) as Dictionary<string, object>;
                }
                catch (Exception ex)
                {
                    throw new BrainUnavailableException("bad JSON from the brain: " + ex.Message, ex);
                }
                if (answer == null)
                    throw new BrainUnavailableException("answer is not a JSON object");
                if (answer.ContainsKey("source") && answer["source"] as string == "fallback")
                    throw new BrainUnavailableException("brain answered with source fallback: " + (answer.ContainsKey("reasoning") ? answer["reasoning"] as string : ""));
                string invalid = validate(answer);
                if (invalid != null)
                    throw new BrainUnavailableException("invalid answer: " + invalid);
                return answer;
            }
            throw new BrainUnavailableException(error);
        }

        /// <summary>Connection failure, timeout or HTTP 5xx: worth one more attempt inside the same budget.</summary>
        private static bool IsTransportError(Exception ex)
        {
            WebException web = ex as WebException;
            if (web != null)
            {
                HttpWebResponse response = web.Response as HttpWebResponse;
                return response == null || (int)response.StatusCode >= 500;
            }
            return ex is IOException || ex is System.Net.Sockets.SocketException || ex is TimeoutException;
        }

        /// <summary>Queues an event for POST /events; never throws, never blocks the duel.</summary>
        public void Event(Dictionary<string, object> envelope)
        {
            string body;
            try { body = ArenaJson.Write(envelope); }
            catch (Exception) { return; }
            lock (_lock)
            {
                if (_queue.Count >= EVENT_QUEUE_MAX)
                    return;
                _queue.Enqueue(body);
                if (_worker == null)
                {
                    _worker = new Thread(Run);
                    _worker.IsBackground = true;
                    _worker.Start();
                }
                Monitor.PulseAll(_lock);
            }
        }

        /// <summary>Waits until the event queue is empty (or the timeout passes).</summary>
        public void Flush(int timeoutMs)
        {
            DateTime end = DateTime.UtcNow.AddMilliseconds(timeoutMs);
            lock (_lock)
            {
                while (_queue.Count > 0 || _inFlight > 0)
                {
                    int left = (int)(end - DateTime.UtcNow).TotalMilliseconds;
                    if (left <= 0)
                        return;
                    Monitor.Wait(_lock, left);
                }
            }
        }

        private void Run()
        {
            while (true)
            {
                string body;
                lock (_lock)
                {
                    while (_queue.Count == 0)
                        Monitor.Wait(_lock);
                    body = _queue.Dequeue();
                    _inFlight++;
                }
                try
                {
                    Post("/events", body, EVENT_TIMEOUT_MS);
                }
                catch (Exception ex)
                {
                    if (Interlocked.Increment(ref _eventErrors) == 1)
                    {
                        Console.WriteLine("ARENA {\"event\":\"brain_events_error\",\"message\":" + ArenaJson.Write(ex.Message) + "}");
                        Console.Out.Flush();
                    }
                }
                lock (_lock)
                {
                    _inFlight--;
                    Monitor.PulseAll(_lock);
                }
            }
        }

        private string Post(string path, string body, int timeoutMs)
        {
            HttpWebRequest request = (HttpWebRequest)WebRequest.Create(_base + path);
            request.Method = "POST";
            request.ContentType = "application/json";
            request.Timeout = timeoutMs;
            request.ReadWriteTimeout = timeoutMs;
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
    }

    /// <summary>
    /// Minimal JSON for the brain protocol. Write: Dictionary&lt;string,object&gt;, IEnumerable, string, bool, numbers,
    /// null. Parse: Dictionary&lt;string,object&gt;, List&lt;object&gt;, string, double, bool, null.
    /// </summary>
    public static class ArenaJson
    {
        public static string Write(object value)
        {
            StringBuilder sb = new StringBuilder();
            Append(sb, value);
            return sb.ToString();
        }

        private static void Append(StringBuilder sb, object v)
        {
            if (v == null)
            {
                sb.Append("null");
                return;
            }
            string s = v as string;
            if (s != null)
            {
                AppendString(sb, s);
                return;
            }
            if (v is bool)
            {
                sb.Append((bool)v ? "true" : "false");
                return;
            }
            if (v is double)
            {
                sb.Append(((double)v).ToString("R", CultureInfo.InvariantCulture));
                return;
            }
            if (v is int || v is long || v is short || v is byte || v is uint || v is ulong || v is ushort)
            {
                sb.Append(Convert.ToString(v, CultureInfo.InvariantCulture));
                return;
            }
            IDictionary<string, object> dict = v as IDictionary<string, object>;
            if (dict != null)
            {
                sb.Append('{');
                bool first = true;
                foreach (KeyValuePair<string, object> pair in dict)
                {
                    if (!first)
                        sb.Append(',');
                    first = false;
                    AppendString(sb, pair.Key);
                    sb.Append(':');
                    Append(sb, pair.Value);
                }
                sb.Append('}');
                return;
            }
            IEnumerable list = v as IEnumerable;
            if (list != null)
            {
                sb.Append('[');
                bool first = true;
                foreach (object item in list)
                {
                    if (!first)
                        sb.Append(',');
                    first = false;
                    Append(sb, item);
                }
                sb.Append(']');
                return;
            }
            throw new ArgumentException("cannot serialize " + v.GetType().Name);
        }

        private static void AppendString(StringBuilder sb, string s)
        {
            sb.Append('"');
            foreach (char c in s)
            {
                if (c == '"' || c == '\\') sb.Append('\\').Append(c);
                else if (c == '\n') sb.Append("\\n");
                else if (c == '\r') sb.Append("\\r");
                else if (c == '\t') sb.Append("\\t");
                else if (c < 0x20) sb.AppendFormat("\\u{0:x4}", (int)c);
                else sb.Append(c);
            }
            sb.Append('"');
        }

        public static object Parse(string text)
        {
            int pos = 0;
            object value = ParseValue(text, ref pos);
            SkipSpace(text, ref pos);
            if (pos != text.Length)
                throw new FormatException("trailing characters at " + pos);
            return value;
        }

        private static void SkipSpace(string t, ref int p)
        {
            while (p < t.Length && (t[p] == ' ' || t[p] == '\t' || t[p] == '\r' || t[p] == '\n'))
                p++;
        }

        private static object ParseValue(string t, ref int p)
        {
            SkipSpace(t, ref p);
            if (p >= t.Length)
                throw new FormatException("unexpected end");
            char c = t[p];
            if (c == '{')
            {
                p++;
                Dictionary<string, object> obj = new Dictionary<string, object>();
                SkipSpace(t, ref p);
                if (p < t.Length && t[p] == '}')
                {
                    p++;
                    return obj;
                }
                while (true)
                {
                    SkipSpace(t, ref p);
                    string key = ParseString(t, ref p);
                    SkipSpace(t, ref p);
                    Expect(t, ref p, ':');
                    obj[key] = ParseValue(t, ref p);
                    SkipSpace(t, ref p);
                    if (p < t.Length && t[p] == ',')
                    {
                        p++;
                        continue;
                    }
                    Expect(t, ref p, '}');
                    return obj;
                }
            }
            if (c == '[')
            {
                p++;
                List<object> list = new List<object>();
                SkipSpace(t, ref p);
                if (p < t.Length && t[p] == ']')
                {
                    p++;
                    return list;
                }
                while (true)
                {
                    list.Add(ParseValue(t, ref p));
                    SkipSpace(t, ref p);
                    if (p < t.Length && t[p] == ',')
                    {
                        p++;
                        continue;
                    }
                    Expect(t, ref p, ']');
                    return list;
                }
            }
            if (c == '"')
                return ParseString(t, ref p);
            if (string.CompareOrdinal(t, p, "true", 0, 4) == 0) { p += 4; return true; }
            if (string.CompareOrdinal(t, p, "false", 0, 5) == 0) { p += 5; return false; }
            if (string.CompareOrdinal(t, p, "null", 0, 4) == 0) { p += 4; return null; }
            int start = p;
            while (p < t.Length && "+-0123456789.eE".IndexOf(t[p]) >= 0)
                p++;
            if (p == start)
                throw new FormatException("unexpected '" + c + "' at " + p);
            return double.Parse(t.Substring(start, p - start), CultureInfo.InvariantCulture);
        }

        private static void Expect(string t, ref int p, char c)
        {
            if (p >= t.Length || t[p] != c)
                throw new FormatException("expected '" + c + "' at " + p);
            p++;
        }

        private static string ParseString(string t, ref int p)
        {
            Expect(t, ref p, '"');
            StringBuilder sb = new StringBuilder();
            while (p < t.Length)
            {
                char c = t[p++];
                if (c == '"')
                    return sb.ToString();
                if (c != '\\')
                {
                    sb.Append(c);
                    continue;
                }
                if (p >= t.Length)
                    break;
                char e = t[p++];
                switch (e)
                {
                    case 'n': sb.Append('\n'); break;
                    case 'r': sb.Append('\r'); break;
                    case 't': sb.Append('\t'); break;
                    case 'b': sb.Append('\b'); break;
                    case 'f': sb.Append('\f'); break;
                    case 'u':
                        if (p + 4 > t.Length)
                            throw new FormatException("bad \\u escape");
                        sb.Append((char)int.Parse(t.Substring(p, 4), NumberStyles.HexNumber, CultureInfo.InvariantCulture));
                        p += 4;
                        break;
                    default: sb.Append(e); break;
                }
            }
            throw new FormatException("unterminated string");
        }
    }
}
