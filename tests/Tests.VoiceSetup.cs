// SysDeck — тесты установки моделей «Записи разговора»: докачка, обрывы, подмена файла, нехватка места, отмена.
// Сеть — свой сервер на 127.0.0.1: он умеет обрывать ответ, не понимать Range и отдавать не то.
// Сборка: tests\run-tests.bat voice

using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using SysDeck.TvStream;
using SysDeck.Voice;

namespace SysDeck.Tests
{
    internal sealed class VoiceServer
    {
        internal sealed class Item
        {
            public byte[] Body;
            public int CutAfter = -1;       // оборвать ответ после стольких байт…
            public int Cuts;                // …столько раз
            public bool NoRange;
            public string Location;
            public ManualResetEvent Hold;   // отдать половину и ждать
            public ManualResetEvent Half = new ManualResetEvent(false);
        }

        private readonly TcpListener _l = new TcpListener(IPAddress.Loopback, 0);
        public readonly Dictionary<string, Item> Items = new Dictionary<string, Item>();
        public readonly List<string> Log = new List<string>();      // «/путь от-байта»
        public readonly string Base;

        public VoiceServer()
        {
            _l.Start();
            Base = "http://127.0.0.1:" + ((IPEndPoint)_l.LocalEndpoint).Port;
            Thread t = new Thread(delegate()
            {
                while (true)
                {
                    TcpClient c;
                    try { c = _l.AcceptTcpClient(); }
                    catch (SocketException) { return; }
                    catch (ObjectDisposedException) { return; }
                    ThreadPool.QueueUserWorkItem(delegate { using (c) try { Serve(c.GetStream()); } catch (IOException) { } });
                }
            });
            t.IsBackground = true;
            t.Start();
        }

        public void Stop() { _l.Stop(); }

        public Item Put(string path, byte[] body)
        {
            Item i = new Item();
            i.Body = body;
            lock (Items) Items[path] = i;
            return i;
        }

        public string Asked() { lock (Log) return string.Join(" ", Log.ToArray()); }
        public void Forget() { lock (Log) Log.Clear(); }

        private void Serve(NetworkStream ns)
        {
            string head = TvHttp.ReadHead(ns);
            if (head == null) return;
            string path = head.Split(' ')[1];
            int from = 0, at = head.IndexOf("Range: bytes=", StringComparison.OrdinalIgnoreCase);
            if (at >= 0) from = int.Parse(head.Substring(at + 13, head.IndexOf('-', at) - at - 13));
            lock (Log) Log.Add(path + ":" + from);
            Item i;
            lock (Items) Items.TryGetValue(path, out i);
            if (i == null) { Head(ns, "404 Not Found", "Content-Length: 0"); return; }
            if (i.Location != null) { Head(ns, "302 Found", "Location: " + i.Location + "\r\nContent-Length: 0"); return; }
            if (i.NoRange) from = 0;
            int n = i.Body.Length - from;
            Head(ns, from > 0 ? "206 Partial Content" : "200 OK", "Content-Length: " + n + (from > 0 ? "\r\nContent-Range: bytes " + from + "-" + (i.Body.Length - 1) + "/" + i.Body.Length : ""));
            if (i.Hold != null)
            {
                ns.Write(i.Body, from, n / 2);
                i.Half.Set();
                i.Hold.WaitOne(10000);
                return;
            }
            if (i.Cuts > 0) { i.Cuts--; n = Math.Min(n, i.CutAfter); }
            ns.Write(i.Body, from, n);
        }

        private static void Head(NetworkStream ns, string status, string more)
        {
            byte[] h = Encoding.ASCII.GetBytes("HTTP/1.1 " + status + "\r\n" + more + "\r\nConnection: close\r\n\r\n");
            ns.Write(h, 0, h.Length);
        }
    }

    internal static class VoiceSetupTests
    {
        internal static string Sha(byte[] b) { return VoiceHash.Of(new MemoryStream(b)); }

        // Маленький комплект того же строения, что настоящий: файлы и архив с одной нужной библиотекой внутри.
        internal static VoicePart[] Kit(VoiceServer s, byte[] sample)
        {
            byte[] tokens = TvSetupTests.Pattern(3000, 3), model = TvSetupTests.Pattern(200000, 5), dll = TvSetupTests.Pattern(40000, 7);
            byte[] zip = TvSetupTests.ZipOf(new TvSetupTests.ZipItem("other/x64/engine.dll", tokens, true), new TvSetupTests.ZipItem("native/engine.dll", dll, true));
            s.Put("/tokens", tokens); s.Put("/sample", sample); s.Put("/zip", zip); s.Put("/model", model);
            return new VoicePart[]
            {
                new VoicePart("словарь", s.Base + "/tokens", @"asr\tokens.txt", tokens.Length, Sha(tokens)),
                new VoicePart("образец", s.Base + "/sample", "sample.wav", sample.Length, Sha(sample)),
                new VoicePart("движок", s.Base + "/zip", "engine.nupkg", zip.Length, Sha(zip), new VoicePart.InnerFile("native/engine.dll", @"engine\engine.dll", Sha(dll), dll.Length)),
                new VoicePart("модель", s.Base + "/model", @"asr\model.onnx", model.Length, Sha(model)),
            };
        }

        private static string Try(VoiceSetup s)
        {
            try { s.Run(); return null; }
            catch (VoiceSetupException ex) { return ex.Message; }
            catch (OperationCanceledException) { return "отмена"; }
        }

        private static string Fine(Func<bool> cancelled) { return null; }

        public static void Run(string tmp)
        {
            int[] retry = VoiceSetup.RetryMs;
            VoiceSetup.RetryMs = new int[] { 1, 1, 1 };
            VoiceServer s = new VoiceServer();
            try
            {
                VoicePart[] kit = Kit(s, TvSetupTests.Pattern(5000, 9));
                Whole(s, kit, Path.Combine(tmp, "a"));
                Broken(s, kit, tmp);
                Cancelling(s, kit, Path.Combine(tmp, "отмена"));
            }
            finally { s.Stop(); VoiceSetup.RetryMs = retry; }
            RealKit();
        }

        private static void Whole(VoiceServer s, VoicePart[] kit, string dir)
        {
            bool markerEarly = false, checkedAll = false;
            long last = 0, whole = 0;
            bool back = false;
            VoiceSetup v = new VoiceSetup(dir, kit, delegate
            {
                markerEarly = VoiceSetup.Installed(dir, kit);
                checkedAll = File.Exists(Path.Combine(dir, @"engine\engine.dll")) && File.Exists(Path.Combine(dir, @"asr\model.onnx"));
                return "не расслышал";
            });
            v.OnProgress = delegate(string t, long got, long total) { if (got < last) back = true; last = got; whole = total; };
            string why = Try(v);
            T.Check("voice setup: a failed check is a failed install", why != null && why.Contains("не расслышал") && !VoiceSetup.Installed(dir, kit), why);
            T.Check("voice setup: the check sees every file, and «installed» is not said before it", checkedAll && !markerEarly);
            T.Check("voice setup: progress only grows, up to the whole size", !back && last == whole && whole == VoiceSetup.TotalBytes(kit), last + "/" + whole);
            T.Eq("voice setup: archive removed after unpacking", false, File.Exists(Path.Combine(dir, "engine.nupkg")));
            T.Eq("voice setup: the right entry of two with one name", kit[2].Inner[0].Sha, VoiceHash.OfFile(Path.Combine(dir, @"engine\engine.dll")));

            s.Forget();
            T.Eq("voice setup: second run succeeds", null, Try(new VoiceSetup(dir, kit, Fine)));
            T.Eq("voice setup: nothing is downloaded twice", "", s.Asked());
            T.Eq("voice setup: installed", true, VoiceSetup.Installed(dir, kit));

            VoicePart[] newer = (VoicePart[])kit.Clone();
            newer[3] = new VoicePart("модель", s.Base + "/model", @"asr\model.onnx", kit[3].Size, new string('0', 64));
            T.Eq("voice setup: another model in the kit — not installed", false, VoiceSetup.Installed(dir, newer));

            // Подмена файла той же длины: быстрая проверка её не видит, повторная установка — видит.
            string model = Path.Combine(dir, @"asr\model.onnx");
            byte[] b = File.ReadAllBytes(model);
            b[100] ^= 1;
            File.WriteAllBytes(model, b);
            s.Forget();
            T.Eq("voice setup: reinstall heals a damaged file", null, Try(new VoiceSetup(dir, kit, Fine)));
            T.Eq("voice setup: only the damaged file is downloaded", "/model:0", s.Asked());
            T.Eq("voice setup: healed file is the right one", kit[3].Sha, VoiceHash.OfFile(model));

            File.WriteAllText(Path.Combine(dir, "voice.json"), "{}");
            VoiceSetup.Remove(dir, kit);
            T.Eq("voice setup: removal leaves the settings alone", "voice.json", string.Join(" ", Array.ConvertAll<string, string>(Directory.GetFiles(dir, "*", SearchOption.AllDirectories), Path.GetFileName)));
            T.Eq("voice setup: removed is not installed", false, VoiceSetup.Installed(dir, kit));
        }

        private static void Broken(VoiceServer s, VoicePart[] kit, string tmp)
        {
            VoiceServer.Item m = s.Items["/model"];
            m.CutAfter = 60000; m.Cuts = 2;
            s.Forget();
            string dir = Path.Combine(tmp, "обрыв");
            T.Eq("voice setup: survives dropped connections", null, Try(new VoiceSetup(dir, kit, Fine)));
            T.Check("voice setup: resumes from the byte it stopped at", s.Asked().EndsWith("/model:0 /model:60000 /model:120000"), s.Asked());

            m.Cuts = 1; m.NoRange = true;
            dir = Path.Combine(tmp, "без Range");
            T.Eq("voice setup: a server that ignores Range", null, Try(new VoiceSetup(dir, kit, Fine)));
            T.Eq("voice setup: the file is not glued from two starts", kit[3].Sha, VoiceHash.OfFile(Path.Combine(dir, @"asr\model.onnx")));
            m.NoRange = false;

            // Обрывы без единого нового байта: сдаёмся, но скачанное остаётся.
            m.CutAfter = 0; m.Cuts = 100;
            dir = Path.Combine(tmp, "глухо");
            Directory.CreateDirectory(Path.Combine(dir, "asr"));
            byte[] half = new byte[90000];
            Array.Copy(m.Body, half, half.Length);
            File.WriteAllBytes(Path.Combine(dir, @"asr\model.onnx.part"), half);
            string why = Try(new VoiceSetup(dir, kit, Fine));
            T.Check("voice setup: gives up with a reason", why != null && why.StartsWith("модель: "), why);
            T.Eq("voice setup: what was downloaded is kept", 90000L, new FileInfo(Path.Combine(dir, @"asr\model.onnx.part")).Length);
            m.Cuts = 0;
            s.Forget();
            T.Eq("voice setup: next attempt succeeds", null, Try(new VoiceSetup(dir, kit, Fine)));
            T.Eq("voice setup: next attempt continues", "/model:90000", s.Asked());

            byte[] good = m.Body;
            m.Body = (byte[])good.Clone();
            m.Body[5] ^= 1;
            dir = Path.Combine(tmp, "подмена");
            bool asked = false;
            s.Forget();
            why = Try(new VoiceSetup(dir, kit, delegate { asked = true; return null; }));
            T.Check("voice setup: a substituted file is refused", why != null && !asked && !VoiceSetup.Installed(dir, kit), why);
            T.Check("voice setup: it was tried twice from scratch", s.Asked().EndsWith("/model:0 /model:0"), s.Asked());
            T.Check("voice setup: nothing of it is left on disk", Directory.GetFiles(Path.Combine(dir, "asr"), "model*").Length == 0);
            m.Body = good;

            s.Items.Remove("/tokens");
            why = Try(new VoiceSetup(Path.Combine(tmp, "404"), kit, Fine));
            T.Check("voice setup: 404 is named", why != null && why.Contains("404"), why);
            s.Put("/tokens", TvSetupTests.Pattern(3000, 3));

            s.Put("/old", new byte[0]).Location = "/tokens";
            VoicePart[] moved = (VoicePart[])kit.Clone();
            moved[0] = new VoicePart("словарь", s.Base + "/old", @"asr\tokens.txt", kit[0].Size, kit[0].Sha);
            T.Eq("voice setup: redirects are followed", null, Try(new VoiceSetup(Path.Combine(tmp, "перенос"), moved, Fine)));
            s.Put("/bad", new byte[0]).Location = "http://[bad";
            moved[0] = new VoicePart("словарь", s.Base + "/bad", @"asr\tokens.txt", kit[0].Size, kit[0].Sha);
            why = Try(new VoiceSetup(Path.Combine(tmp, "мимо"), moved, Fine));
            T.Check("voice setup: a redirect to nonsense is an error, not a crash", why != null && why.StartsWith("словарь"), why);

            VoiceSetup v = new VoiceSetup(Path.Combine(tmp, "тесно"), kit, Fine);
            v.FreeSpace = delegate { return 50L << 20; };
            s.Forget();
            why = Try(v);
            T.Check("voice setup: no space is said before the download", why != null && why.Contains("50") && s.Asked() == "", why);
        }

        private static void Cancelling(VoiceServer s, VoicePart[] kit, string dir)
        {
            VoiceServer.Item m = s.Items["/model"];
            m.Hold = new ManualResetEvent(false);
            VoiceSetup v = new VoiceSetup(dir, kit, Fine);
            string why = null;
            Thread t = new Thread(delegate() { why = Try(v); });
            t.Start();
            bool half = m.Half.WaitOne(10000);
            Thread.Sleep(100);
            v.Cancel();
            bool quick = t.Join(3000);
            T.Check("voice setup: cancel does not wait for the server", half && quick && why == "отмена", why);
            m.Hold.Set();
            m.Hold = null;
            long part = new FileInfo(Path.Combine(dir, @"asr\model.onnx.part")).Length;
            s.Forget();
            T.Eq("voice setup: resumes after a cancel", null, Try(new VoiceSetup(dir, kit, Fine)));
            T.Check("voice setup: cancelled download is continued, not restarted", part > 0 && s.Asked() == "/model:" + part, s.Asked());
        }

        // Комплект, который получит человек: адреса закреплены, пути движка указывают на файлы из него же.
        private static void RealKit()
        {
            List<string> files = new List<string>();
            foreach (VoicePart p in VoicePackage.Parts())
            {
                bool pinned = p.Url.StartsWith("https://") && p.Sha.Length == 64 && p.Size > 0
                    && (p.Url.Contains("/resolve/") ? !p.Url.Contains("/resolve/main/") : p.Url.Contains("nuget.org") || p.Url.Contains("github.com"));
                T.Check("voice kit: pinned source of " + p.File, pinned, p.Url);
                if (p.Inner.Length == 0) files.Add(Path.Combine("K:\\", p.File));
                foreach (VoicePart.InnerFile f in p.Inner) files.Add(Path.Combine("K:\\", f.File));
            }
            VoiceModelPaths m = VoicePackage.Paths("K:\\", false);
            foreach (string f in new string[] { m.Encoder, m.Decoder, m.Joiner, m.Tokens, m.Vad, m.Segmentation, m.Embedding, VoicePackage.SamplePath("K:\\") })
                T.Check("voice kit: the engine's file is downloaded: " + Path.GetFileName(f), files.Contains(f));
        }
    }
}
