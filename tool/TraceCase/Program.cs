// tracecase: the small tool the workflow uses to talk to Analysis Services and SQL Server.
//
//   tracecase info  --as <connection>                                   server version and edition, as JSON
//   tracecase tmsl  --as <connection> --file <tmsl.json> [--var K=V]...  run a TMSL script ({{K}} replaced by V)
//   tracecase dax   --as <connection> --db <database> --file <q.dax> --out <result.csv>
//   tracecase trace --as <connection> --db <database> --file <q.dax> --out <folder>
//   tracecase sql   --sql <connection> --file <script.sql> [--out <result.csv>] [--var K=V]...
//
// The trace command clears the cache, runs one DAX query under a server trace (QueryEnd, VertiPaqSEQueryEnd,
// VertiPaqSEQueryCacheMatch, DAXQueryPlan) and writes what the engine said: the xmSQL of each storage engine
// query, the logical and physical plans, and counts. It does not ask the server for durations or CPU time,
// and writes none: this repository publishes no timing (see README).

using System;
using System.Collections.Generic;
using System.Data.SqlClient;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using Microsoft.AnalysisServices.AdomdClient;
using AS = Microsoft.AnalysisServices;
using TOM = Microsoft.AnalysisServices.Tabular;

namespace TraceCase
{
    internal static class Program
    {
        private static int Main(string[] args)
        {
            Thread.CurrentThread.CurrentCulture = CultureInfo.InvariantCulture;
            if (args.Length == 0) { Usage(); return 64; }
            var opts = Options.Parse(args.Skip(1).ToArray());
            try
            {
                switch (args[0].ToLowerInvariant())
                {
                    case "info": return Info(opts);
                    case "tmsl": return Tmsl(opts);
                    case "dax": return Dax(opts);
                    case "trace": return Trace(opts);
                    case "sql": return Sql(opts);
                    default: Usage(); return 64;
                }
            }
            catch (UsageException ex)
            {
                Console.Error.WriteLine("usage error: " + ex.Message);
                Usage();
                return 64;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine(ex.GetType().Name + ": " + ex.Message);
                return 1;
            }
        }

        private static void Usage()
        {
            Console.Error.WriteLine("tracecase info|tmsl|dax|trace|sql (see the comment at the top of Program.cs)");
        }

        // ---------------------------------------------------------------- info

        private static int Info(Options o)
        {
            using (var srv = new TOM.Server())
            {
                srv.Connect(o.Required("as"));
                var json = "{\n" +
                    "  \"version\": " + Json.Str(srv.Version) + ",\n" +
                    "  \"edition\": " + Json.Str(srv.Edition.ToString()) + ",\n" +
                    "  \"product_name\": " + Json.Str(srv.ProductName) + ",\n" +
                    "  \"server_mode\": " + Json.Str(srv.ServerMode.ToString()) + "\n}\n";
                var outPath = o.Get("out");
                if (outPath != null) File.WriteAllText(outPath, json, new UTF8Encoding(false));
                Console.Write(json);
            }
            return 0;
        }

        // ---------------------------------------------------------------- tmsl

        private static int Tmsl(Options o)
        {
            var text = o.Substitute(File.ReadAllText(o.Required("file")));
            using (var srv = new TOM.Server())
            {
                srv.Connect(o.Required("as"));
                var results = srv.Execute(text);
                var failed = false;
                foreach (AS.XmlaResult r in results)
                    foreach (AS.XmlaMessage m in r.Messages)
                    {
                        var isError = m is AS.XmlaError;
                        failed |= isError;
                        Console.WriteLine((isError ? "error: " : "message: ") + m.Description);
                    }
                if (failed) return 2;
            }
            Console.WriteLine("tmsl ok: " + Path.GetFileName(o.Required("file")));
            return 0;
        }

        // ---------------------------------------------------------------- dax

        private static int Dax(Options o)
        {
            var query = o.Substitute(File.ReadAllText(o.Required("file")));
            using (var conn = new AdomdConnection(AdomdConnectionString(o)))
            {
                conn.Open();
                using (var cmd = conn.CreateCommand())
                {
                    cmd.CommandText = query;
                    cmd.CommandTimeout = 0;
                    using (var reader = cmd.ExecuteReader())
                    {
                        var rows = Csv.Write(reader, o.Required("out"));
                        Console.WriteLine("dax ok: " + Path.GetFileName(o.Required("file")) + ", " + rows + " rows");
                    }
                }
            }
            return 0;
        }

        private static string AdomdConnectionString(Options o)
        {
            var cs = o.Required("as") + ";Catalog=" + o.Required("db");
            var role = o.Get("role");
            if (role != null) cs += ";Roles=" + role;
            var user = o.Get("effective-user");
            if (user != null) cs += ";EffectiveUserName=" + user;
            return cs;
        }

        // ---------------------------------------------------------------- trace

        private sealed class Captured
        {
            public string Event;
            public int Subclass;
            public string Text;
        }

        private static int Trace(Options o)
        {
            var db = o.Required("db");
            var outDir = o.Required("out");
            var mode = (o.Get("mode") ?? "subscribe").ToLowerInvariant();
            Directory.CreateDirectory(outDir);
            var marker = "tracecase-" + Guid.NewGuid().ToString("N");
            var query = "// " + marker + "\n" + o.Substitute(File.ReadAllText(o.Required("file")));
            long resultRows;
            List<Captured> events;
            switch (mode)
            {
                case "subscribe": events = CollectBySubscription(o, db, query, marker, out resultRows); break;
                case "session": events = CollectBySessionTrace(o, db, query, out resultRows); break;
                case "xevent": events = CollectByXEvent(o, db, query, marker, out resultRows); break;
                default: throw new UsageException("--mode is subscribe, session or xevent");
            }
            Console.WriteLine("trace mode " + mode + ": " + events.Count + " events kept");
            return Summarize(o, outDir, events, resultRows);
        }

        private static string ClearCacheXmla(string databaseId) =>
            "<ClearCache xmlns=\"http://schemas.microsoft.com/analysisservices/2003/engine\"><Object><DatabaseID>"
            + databaseId + "</DatabaseID></Object></ClearCache>";

        private static readonly AS.TraceEventClass[] Wanted =
        {
            AS.TraceEventClass.QueryEnd, AS.TraceEventClass.VertiPaqSEQueryEnd,
            AS.TraceEventClass.VertiPaqSEQueryCacheMatch, AS.TraceEventClass.DAXQueryPlan
        };

        // Mode "subscribe": a server trace set up as DAX Studio sets up its query trace (QueryTraceEngine.cs,
        // TraceEventFactory.cs): AMO Server and Trace, the same columns minus Duration and CpuTime (not requested
        // here), DiscoverBegin and CommandBegin as heartbeat events, pings until the trace delivers.
        private static List<Captured> CollectBySubscription(Options o, string db, string query, string marker, out long resultRows)
        {
            var events = new List<Captured>();
            var gate = new object();
            string sessionId = null;
            var seen = 0;
            resultRows = 0;
            var ping = "// " + marker + "-ping\nEVALUATE { 1 }";
            using (var srv = new AS.Server())
            using (var conn = new AdomdConnection(AdomdConnectionString(o)))
            {
                srv.Connect(o.Required("as"));
                conn.Open();
                var trace = srv.Traces.Add("tracecase_" + Guid.NewGuid().ToString("N"));
                foreach (var cls in new[] { AS.TraceEventClass.DiscoverBegin, AS.TraceEventClass.CommandBegin }.Concat(Wanted))
                {
                    var ev = new AS.TraceEvent(cls);
                    ev.Columns.Add(AS.TraceColumn.EventClass);
                    ev.Columns.Add(AS.TraceColumn.TextData);
                    ev.Columns.Add(AS.TraceColumn.CurrentTime);
                    ev.Columns.Add(AS.TraceColumn.EventSubclass);
                    if (cls != AS.TraceEventClass.VertiPaqSEQueryCacheMatch) ev.Columns.Add(AS.TraceColumn.StartTime);
                    ev.Columns.Add(AS.TraceColumn.Spid);
                    ev.Columns.Add(AS.TraceColumn.SessionID);
                    ev.Columns.Add(AS.TraceColumn.ActivityID);
                    trace.Events.Add(ev);
                }
                trace.StopTime = DateTime.UtcNow.AddHours(2);
                trace.Update(AS.UpdateOptions.Default, AS.UpdateMode.CreateOrReplace);
                trace.OnEvent += (s, e) =>
                {
                    lock (gate)
                    {
                        seen++;
                        var text = e.TextData ?? "";
                        if (sessionId == null && e.SessionID != null && string.Equals(e.SessionID, conn.SessionID, StringComparison.OrdinalIgnoreCase))
                            sessionId = e.SessionID;
                        if (sessionId == null && e.EventClass == AS.TraceEventClass.QueryEnd && text.Contains(marker + "-ping"))
                            sessionId = e.SessionID;
                        if (sessionId == null || !string.Equals(e.SessionID, sessionId, StringComparison.OrdinalIgnoreCase)) return;
                        events.Add(new Captured { Event = e.EventClass.ToString(), Subclass = (int)e.EventSubclass, Text = text });
                        Monitor.PulseAll(gate);
                    }
                };
                trace.Start();
                try
                {
                    var ready = false;
                    for (var i = 0; i < 40 && !ready; i++)
                    {
                        conn.GetSchemaDataSet("DISCOVER_SESSIONS", null);
                        Run(conn, ping, ref resultRows);
                        Thread.Sleep(1000);
                        lock (gate) ready = sessionId != null;
                    }
                    if (!ready)
                    {
                        int seenCount;
                        lock (gate) seenCount = seen;
                        throw new InvalidOperationException("invalid collection: the trace never delivered the ping of this connection (" + seenCount + " events seen from any session)");
                    }
                    lock (gate) events.Clear();
                    srv.Execute(ClearCacheXmla(srv.Databases.GetByName(db).ID));
                    resultRows = 0;
                    Run(conn, query, ref resultRows);
                    if (!WaitFor(events, gate, marker, 120000))
                        throw new InvalidOperationException("invalid collection: no QueryEnd event for the traced query");
                    Thread.Sleep(1000);
                }
                finally
                {
                    trace.Stop();
                    trace.Drop();
                }
            }
            lock (gate) return events.ToList();
        }

        // Mode "session": the session trace of an AMO connection, which reports the events of the commands
        // run on that same connection; the query is run through it.
        private static List<Captured> CollectBySessionTrace(Options o, string db, string query, out long resultRows)
        {
            var events = new List<Captured>();
            var gate = new object();
            resultRows = 0;
            using (var srv = new AS.Server())
            {
                srv.Connect(o.Required("as") + ";Catalog=" + db);
                srv.SessionTrace.OnEvent += (s, e) =>
                {
                    lock (gate) events.Add(new Captured { Event = e.EventClass.ToString(), Subclass = (int)e.EventSubclass, Text = e.TextData ?? "" });
                };
                srv.SessionTrace.Start();
                try
                {
                    srv.Execute(ClearCacheXmla(srv.Databases.GetByName(db).ID));
                    Thread.Sleep(500);
                    lock (gate) events.Clear();
                    var props = new System.Collections.Hashtable { { "Catalog", db } };
                    using (var reader = srv.ExecuteReader(query, out AS.XmlaResultCollection results, props, true))
                    {
                        while (reader.Read()) resultRows++;
                    }
                    Thread.Sleep(3000);
                }
                finally
                {
                    srv.SessionTrace.Stop();
                }
            }
            lock (gate) return events.Where(e => Wanted.Any(w => w.ToString() == e.Event)).ToList();
        }

        // Mode "xevent": an Extended Events session of Analysis Services written to an .xel file, read back
        // with XELite after the session is deleted.
        private static List<Captured> CollectByXEvent(Options o, string db, string query, string marker, out long resultRows)
        {
            resultRows = 0;
            var folder = o.Required("xel-folder");
            Directory.CreateDirectory(folder);
            var name = "tracecase_" + Guid.NewGuid().ToString("N").Substring(0, 12);
            var file = Path.Combine(folder, name + ".xel");
            var create =
                "<Create xmlns=\"http://schemas.microsoft.com/analysisservices/2003/engine\"><ObjectDefinition><Trace><ID>" + name + "</ID><Name>" + name + "</Name>" +
                "<XEvent xmlns=\"http://schemas.microsoft.com/analysisservices/2011/engine/300/300\">" +
                "<event_session name=\"" + name + "\" dispatchLatency=\"0\" maxEventSize=\"0\" maxMemory=\"4\" memoryPartition=\"none\" eventRetentionMode=\"AllowSingleEventLoss\" trackCausality=\"true\">" +
                string.Concat(Wanted.Select(w => "<event package=\"AS\" name=\"" + w + "\" />")) +
                "<target package=\"package0\" name=\"event_file\"><parameter name=\"filename\" value=\"" + file + "\" /></target>" +
                "</event_session></XEvent></Trace></ObjectDefinition></Create>";
            string sessionId;
            using (var srv = new AS.Server())
            using (var conn = new AdomdConnection(AdomdConnectionString(o)))
            {
                srv.Connect(o.Required("as"));
                conn.Open();
                sessionId = conn.SessionID;
                ThrowOnErrors(srv.Execute(create));
                try
                {
                    Thread.Sleep(2000);
                    srv.Execute(ClearCacheXmla(srv.Databases.GetByName(db).ID));
                    Run(conn, query, ref resultRows);
                    Thread.Sleep(3000);
                }
                finally
                {
                    srv.Execute("<Delete xmlns=\"http://schemas.microsoft.com/analysisservices/2003/engine\"><Object><TraceID>" + name + "</TraceID></Object></Delete>");
                }
            }
            Thread.Sleep(2000);
            var events = new List<Captured>();
            var all = 0;
            foreach (var xel in Directory.GetFiles(folder, name + "*.xel"))
            {
                var streamer = new Microsoft.SqlServer.XEvent.XELite.XEFileEventStreamer(xel);
                streamer.ReadEventStream(xe =>
                {
                    all++;
                    string F(string k) => xe.Fields.TryGetValue(k, out var v) && v != null ? Convert.ToString(v, CultureInfo.InvariantCulture) : null;
                    var session = F("SessionID");
                    var text = F("TextData") ?? "";
                    if (session != null && !string.Equals(session, sessionId, StringComparison.OrdinalIgnoreCase) && !text.Contains(marker)) return System.Threading.Tasks.Task.CompletedTask;
                    int.TryParse(F("EventSubclass") ?? "0", out var sub);
                    events.Add(new Captured { Event = xe.Name, Subclass = sub, Text = text });
                    return System.Threading.Tasks.Task.CompletedTask;
                }, CancellationToken.None).GetAwaiter().GetResult();
            }
            Console.WriteLine("xevent file events read: " + all);
            return events;
        }

        private static void ThrowOnErrors(AS.XmlaResultCollection results)
        {
            foreach (AS.XmlaResult r in results)
                foreach (AS.XmlaMessage m in r.Messages)
                    if (m is AS.XmlaError) throw new InvalidOperationException(m.Description);
        }

        private static int Summarize(Options o, string outDir, List<Captured> got, long resultRows)
        {
            var se = got.Where(e => e.Event == "VertiPaqSEQueryEnd").ToList();
            var scans = se.Where(e => e.Subclass == 0).ToList();          // VertiPaq Scan
            var internalScans = se.Where(e => e.Subclass != 0).ToList();  // VertiPaq Scan Internal
            var cacheMatches = got.Count(e => e.Event == "VertiPaqSEQueryCacheMatch");
            var logical = got.Where(e => e.Event == "DAXQueryPlan" && e.Subclass == 1).Select(e => e.Text).ToList();
            var physical = got.Where(e => e.Event == "DAXQueryPlan" && e.Subclass == 2).Select(e => e.Text).ToList();

            // Real trace check: a query that reads the model must leave storage engine events and both plans.
            var problems = new List<string>();
            if (se.Count == 0 && cacheMatches == 0) problems.Add("no VertiPaqSEQueryEnd or cache match event");
            if (logical.Count == 0) problems.Add("no logical plan (DAXQueryPlan subclass 1)");
            if (physical.Count == 0) problems.Add("no physical plan (DAXQueryPlan subclass 2)");

            var sb = new StringBuilder();
            var n = 0;
            long volume = 0;
            var callbackScans = 0;
            foreach (var e in scans)
            {
                n++;
                var v = EstimatedRows(e.Text);
                volume += Math.Max(0, v);
                var callback = e.Text.IndexOf("CallbackDataID", StringComparison.OrdinalIgnoreCase) >= 0;
                if (callback) callbackScans++;
                sb.AppendLine("-- storage engine query " + n + (callback ? " (CallbackDataID)" : ""));
                sb.AppendLine(e.Text.TrimEnd());
                sb.AppendLine();
            }
            File.WriteAllText(Path.Combine(outDir, "xmsql.txt"), sb.ToString(), new UTF8Encoding(false));
            File.WriteAllText(Path.Combine(outDir, "plan_logical.txt"), string.Join("\n\n", logical), new UTF8Encoding(false));
            File.WriteAllText(Path.Combine(outDir, "plan_physical.txt"), string.Join("\n\n", physical), new UTF8Encoding(false));

            var summary = "{\n" +
                "  \"query_file\": " + Json.Str(Path.GetFileName(o.Required("file"))) + ",\n" +
                "  \"collection_mode\": " + Json.Str(o.Get("mode") ?? "subscribe") + ",\n" +
                "  \"session_events\": " + got.Count + ",\n" +
                "  \"se_queries\": " + scans.Count + ",\n" +
                "  \"se_internal_queries\": " + internalScans.Count + ",\n" +
                "  \"se_cache_matches\": " + cacheMatches + ",\n" +
                "  \"se_queries_with_callback\": " + callbackScans + ",\n" +
                "  \"se_rows_materialized\": " + volume + ",\n" +
                "  \"result_rows\": " + resultRows + ",\n" +
                "  \"collection_valid\": " + (problems.Count == 0 ? "true" : "false") + ",\n" +
                "  \"collection_problems\": [" + string.Join(", ", problems.Select(Json.Str)) + "]\n}\n";
            File.WriteAllText(Path.Combine(outDir, "summary.json"), summary, new UTF8Encoding(false));
            Console.WriteLine("trace " + Path.GetFileName(o.Required("file")) + ": " + scans.Count + " storage engine queries, "
                              + callbackScans + " with CallbackDataID, " + volume + " rows materialized, " + resultRows + " result rows");
            if (problems.Count > 0)
            {
                Console.Error.WriteLine("invalid collection: " + string.Join("; ", problems));
                return 3;
            }
            return 0;
        }

        private static void Run(AdomdConnection conn, string dax, ref long rows)
        {
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = dax;
                cmd.CommandTimeout = 0;
                using (var reader = cmd.ExecuteReader())
                    while (reader.Read()) rows++;
            }
        }

        private static bool WaitFor(List<Captured> events, object gate, string marker, int timeoutMs)
        {
            var until = DateTime.UtcNow.AddMilliseconds(timeoutMs);
            lock (gate)
            {
                while (true)
                {
                    if (events.Any(e => e.Event == "QueryEnd" && e.Text.Contains(marker)
                                        && (marker.EndsWith("-ping") || !e.Text.Contains(marker + "-ping"))))
                        return true;
                    var left = until - DateTime.UtcNow;
                    if (left <= TimeSpan.Zero) return false;
                    Monitor.Wait(gate, left);
                }
            }
        }

        // The last line of a VertiPaqSEQueryEnd text, "[Estimated size (volume, marshalling bytes): 168, 2688]":
        // the first number is the rows the scan returns to the formula engine.
        private static readonly Regex EstimatedSize = new Regex(@"Estimated size\s*\(\s*volume,\s*marshalling bytes\s*\)\s*:\s*([0-9]+)\s*,", RegexOptions.IgnoreCase);

        private static long EstimatedRows(string text)
        {
            var m = EstimatedSize.Match(text ?? "");
            return m.Success ? long.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) : -1;
        }

        // ---------------------------------------------------------------- sql

        private static int Sql(Options o)
        {
            var script = o.Substitute(File.ReadAllText(o.Required("file")));
            var batches = Regex.Split(script, @"^\s*GO\s*$", RegexOptions.Multiline | RegexOptions.IgnoreCase)
                               .Where(b => b.Trim().Length > 0).ToList();
            var outPath = o.Get("out");
            using (var conn = new SqlConnection(o.Required("sql")))
            {
                // Informational messages (RESTORE reports its throughput) are not printed.
                conn.InfoMessage += (s, e) => { };
                conn.Open();
                for (var i = 0; i < batches.Count; i++)
                {
                    using (var cmd = new SqlCommand(batches[i], conn) { CommandTimeout = 0 })
                    {
                        if (outPath != null && i == batches.Count - 1)
                        {
                            using (var reader = cmd.ExecuteReader())
                            {
                                var rows = Csv.Write(reader, outPath);
                                Console.WriteLine("sql ok: " + Path.GetFileName(o.Required("file")) + ", " + rows + " rows");
                            }
                        }
                        else cmd.ExecuteNonQuery();
                    }
                }
            }
            if (outPath == null) Console.WriteLine("sql ok: " + Path.GetFileName(o.Required("file")));
            return 0;
        }
    }

    // -------------------------------------------------------------------- helpers

    internal sealed class UsageException : Exception
    {
        public UsageException(string message) : base(message) { }
    }

    internal sealed class Options
    {
        private readonly Dictionary<string, string> _values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, string> _vars = new Dictionary<string, string>();

        public static Options Parse(string[] args)
        {
            var o = new Options();
            for (var i = 0; i < args.Length; i++)
            {
                if (!args[i].StartsWith("--")) throw new UsageException("unexpected argument " + args[i]);
                var key = args[i].Substring(2);
                if (i + 1 >= args.Length) throw new UsageException("--" + key + " needs a value");
                var value = args[++i];
                if (key == "var")
                {
                    var eq = value.IndexOf('=');
                    if (eq <= 0) throw new UsageException("--var takes NAME=VALUE");
                    o._vars[value.Substring(0, eq)] = value.Substring(eq + 1);
                }
                else o._values[key] = value;
            }
            return o;
        }

        public string Get(string key) => _values.TryGetValue(key, out var v) ? v : null;

        public string Required(string key) => Get(key) ?? throw new UsageException("--" + key + " is required");

        public string Substitute(string text)
        {
            foreach (var kv in _vars) text = text.Replace("{{" + kv.Key + "}}", kv.Value);
            var left = Regex.Match(text, @"\{\{[A-Za-z0-9_]+\}\}");
            if (left.Success) throw new UsageException("no --var given for " + left.Value);
            return text;
        }
    }

    internal static class Csv
    {
        public static long Write(System.Data.IDataReader reader, string path)
        {
            long rows = 0;
            var dir = Path.GetDirectoryName(Path.GetFullPath(path));
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            using (var w = new StreamWriter(path, false, new UTF8Encoding(false)))
            {
                w.NewLine = "\n";
                w.WriteLine(string.Join(",", Enumerable.Range(0, reader.FieldCount).Select(i => Quote(reader.GetName(i)))));
                while (reader.Read())
                {
                    rows++;
                    var cells = new string[reader.FieldCount];
                    for (var i = 0; i < reader.FieldCount; i++)
                        cells[i] = reader.IsDBNull(i) ? "" : Quote(Format(reader.GetValue(i)));
                    // A single empty cell would make an empty line; write it as "" so the row is still there.
                    w.WriteLine(cells.Length == 1 && cells[0] == "" ? "\"\"" : string.Join(",", cells));
                }
            }
            return rows;
        }

        private static string Format(object v)
        {
            switch (v)
            {
                case decimal d: return d.ToString(CultureInfo.InvariantCulture);
                case double x: return x.ToString("R", CultureInfo.InvariantCulture);
                case float f: return f.ToString("R", CultureInfo.InvariantCulture);
                case DateTime t: return t.TimeOfDay == TimeSpan.Zero ? t.ToString("yyyy-MM-dd") : t.ToString("yyyy-MM-ddTHH:mm:ss");
                case bool b: return b ? "true" : "false";
                default: return Convert.ToString(v, CultureInfo.InvariantCulture);
            }
        }

        private static string Quote(string s)
        {
            if (s == null) return "";
            return s.IndexOfAny(new[] { ',', '"', '\n', '\r' }) >= 0 ? "\"" + s.Replace("\"", "\"\"") + "\"" : s;
        }
    }

    internal static class Json
    {
        public static string Str(string s)
        {
            if (s == null) return "null";
            var sb = new StringBuilder("\"");
            foreach (var c in s)
            {
                switch (c)
                {
                    case '"': sb.Append("\\\""); break;
                    case '\\': sb.Append("\\\\"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\t': sb.Append("\\t"); break;
                    default:
                        if (c < 0x20) sb.Append("\\u").Append(((int)c).ToString("x4")); else sb.Append(c);
                        break;
                }
            }
            return sb.Append('"').ToString();
        }
    }
}
