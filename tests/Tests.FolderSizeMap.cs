// SysDeck — область «foldersize», карта тома: дерево папок с итогами, которое строится один раз и дальше
// обновляется только там, где что-то изменилось. Проверяется на настоящих папках во временном каталоге:
// итоги после обхода, ссылки и имена-ловушки, изменения глубоко внутри, переименование, удаление,
// переполнение наблюдателя, движок панели поверх карты, перенос итогов из индекса $MFT и разбор ответа
// FSCTL_GET_RETRIEVAL_POINTERS. Сырой том не читается: для этого нужны права администратора.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using SysDeck.FolderSize;

namespace SysDeck.Tests
{
    internal static partial class FolderSizeTests
    {
        private const int MapWaitMs = 30000;

        [DllImport("kernel32.dll")]
        private static extern IntPtr GetCurrentThread();

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool SetThreadPriority(IntPtr thread, int priority);

        private static void MapTests(Tree t)
        {
            MapParentOf();
            MapFromNtfs();
            MapRetrievalPointers();
            MapTableLimit();
            MapBackgroundIo();
            MapBackgroundMeasure(t);
            // Дальше проверяется логика карты, а не очередь к диску: фоновый приоритет проверен выше отдельно.
            BackgroundIo.Enabled = false;
            try
            {
                MapCrawl(t);
                MapLive();
                MapLongRename();
                MapChangeWhileRead();
                MapFullPassPause();
                MapWatcherRoom();
                MapTableLater();
                MapTableBroken();
                MapWalkEndsMeanwhile();
                MapEngine();
            }
            finally { BackgroundIo.Enabled = true; }
        }

        private static bool WaitFor(Func<bool> done, int timeoutMs)
        {
            DateTime until = DateTime.UtcNow.AddMilliseconds(timeoutMs);
            while (!done())
            {
                if (DateTime.UtcNow > until) return false;
                Thread.Sleep(50);
            }
            return true;
        }

        private static MapEntry ReadOne(VolumeMap map, string dir, string name)
        {
            return map.Read(dir, new string[] { name })[0];
        }

        // ---------- пути без Path.GetDirectoryName ----------
        private static void MapParentOf()
        {
            T.Eq("map: parent of a top folder is the drive root", @"C:\", VolumeMap.ParentOf(@"C:\a"));
            T.Eq("map: parent of a nested folder", @"C:\a", VolumeMap.ParentOf(@"C:\a\b\"));
            T.Eq("map: the drive root has no parent", null, VolumeMap.ParentOf(@"C:\"));
            string deep = @"C:\" + new string('x', 300) + @"\y";
            T.Eq("map: a path over 260 characters still has a parent", @"C:\" + new string('x', 300), VolumeMap.ParentOf(deep));
        }

        // ---------- итоги из индекса $MFT переносятся в карту как есть ----------
        private static void MapFromNtfs()
        {
            Dictionary<uint, NtfsVolumeIndex.DirNode> dirs = new Dictionary<uint, NtfsVolumeIndex.DirNode>();
            NtfsVolumeIndex.DirNode root = new NtfsVolumeIndex.DirNode();
            root.ChildDirs = new List<uint> { 5, 41, 99 };            // 5 — сам корень, 99 — нет в таблице: оба пропускаются
            root.DirectBytes = 10; root.DirectFiles = 1;
            root.TotalBytes = 160; root.TotalFiles = 4; root.TotalDirs = 2;
            NtfsVolumeIndex.DirNode a = new NtfsVolumeIndex.DirNode();
            a.Name = "a"; a.Parent = 5; a.ChildDirs = new List<uint> { 42 };
            a.DirectBytes = 100; a.DirectFiles = 2;
            a.TotalBytes = 150; a.TotalFiles = 3; a.TotalDirs = 1;
            NtfsVolumeIndex.DirNode b = new NtfsVolumeIndex.DirNode();
            b.Name = "b"; b.Parent = 41;
            b.DirectBytes = 50; b.DirectFiles = 1;
            b.TotalBytes = 50; b.TotalFiles = 1;
            dirs[5] = root; dirs[41] = a; dirs[42] = b;

            MapNode top = VolumeMap.FromNtfs(dirs, @"Q:\");
            T.Eq("mft map: root total", 160L, top.Bytes);
            T.Eq("mft map: only real children are attached", 1, top.Kids == null ? 0 : top.Kids.Count);
            MapNode na = top.Kids != null && top.Kids.Count > 0 ? top.Kids[0] : null;
            T.Check("mft map: the child keeps its name, parent and subtree totals",
                    na != null && na.Name == "a" && na.Parent == top && na.Bytes == 150 && na.Files == 3 && na.Dirs == 1 && na.OwnBytes == 100,
                    na == null ? "no child" : na.Name + " " + na.Bytes);
            MapNode nb = na != null && na.Kids != null && na.Kids.Count > 0 ? na.Kids[0] : null;
            T.Check("mft map: grandchildren are attached too", nb != null && nb.Name == "b" && nb.Bytes == 50 && nb.Parent == na);
            T.Check("mft map: every node counts as read", top.Listed && top.Pending == 0 && na != null && na.Pending == 0);

            bool threw = false;
            try { VolumeMap.FromNtfs(new Dictionary<uint, NtfsVolumeIndex.DirNode>(), @"Q:\"); }
            catch (InvalidDataException) { threw = true; }
            T.Check("mft map: an index without the root record is refused", threw);
        }

        // ---------- отрезки $MFT, которые отдаёт NTFS ----------
        private static void MapRetrievalPointers()
        {
            byte[] b = RetrievalBuffer(0, new long[] { 10, 100, 25, 500 });
            List<MftIndexBuilder.Extent> extents = new List<MftIndexBuilder.Extent>();
            long next = MftIndexBuilder.ParseRetrievalPointers(b, b.Length, extents);
            T.Eq("retrieval pointers: two extents", 2, extents.Count);
            T.Check("retrieval pointers: lengths are VCN differences",
                    extents.Count == 2 && extents[0].Lcn == 100 && extents[0].Clusters == 10 && extents[1].Lcn == 500 && extents[1].Clusters == 15);
            T.Eq("retrieval pointers: the continuation VCN is the last NextVcn", 25L, next);

            List<MftIndexBuilder.Extent> more = new List<MftIndexBuilder.Extent>();
            byte[] tail = RetrievalBuffer(25, new long[] { 40, 900 });
            MftIndexBuilder.ParseRetrievalPointers(tail, tail.Length, more);
            T.Check("retrieval pointers: a continued answer starts from its own VCN", more.Count == 1 && more[0].Clusters == 15 && more[0].Lcn == 900);

            byte[] hole = RetrievalBuffer(0, new long[] { 10, -1 });
            bool refused = false;
            try { MftIndexBuilder.ParseRetrievalPointers(hole, hole.Length, new List<MftIndexBuilder.Extent>()); }
            catch (NotSupportedException) { refused = true; }
            T.Check("retrieval pointers: an extent with no disk space is refused", refused);

            bool truncated = false;
            try { MftIndexBuilder.ParseRetrievalPointers(b, 24, new List<MftIndexBuilder.Extent>()); }
            catch (InvalidDataException) { truncated = true; }
            T.Check("retrieval pointers: a truncated answer is refused", truncated);
        }

        private static byte[] RetrievalBuffer(long startVcn, long[] pairs)
        {
            byte[] b = new byte[16 + pairs.Length * 8];
            BitConverter.GetBytes(pairs.Length / 2).CopyTo(b, 0);
            BitConverter.GetBytes(startVcn).CopyTo(b, 8);
            for (int i = 0; i < pairs.Length; i++) BitConverter.GetBytes(pairs[i]).CopyTo(b, 16 + i * 8);
            return b;
        }

        // ---------- фоновый режим ввода-вывода ----------
        private static void MapBackgroundIo()
        {
            bool on = false, again = false, off = false, refusedTwice = false, leftMode = false;
            int error = 0, endError = 0;
            Thread th = new Thread(delegate()
            {
                BackgroundIo.Begin();
                on = BackgroundIo.IsOn;
                // Windows сама подтверждает режим: второй вход отвергается с ERROR_THREAD_MODE_ALREADY_BACKGROUND.
                refusedTwice = !SetThreadPriority(GetCurrentThread(), 0x00010000);
                error = Marshal.GetLastWin32Error();
                BackgroundIo.Begin();
                again = BackgroundIo.IsOn;
                BackgroundIo.End();
                off = !BackgroundIo.IsOn;
                // Уже вне режима: повторный выход отвергается с ERROR_THREAD_MODE_NOT_BACKGROUND.
                leftMode = !SetThreadPriority(GetCurrentThread(), 0x00020000);
                endError = Marshal.GetLastWin32Error();
            });
            th.Start();
            th.Join();
            T.Check("background io: the thread enters background mode", on);
            T.Check("background io: Windows reports the thread as already in background mode", refusedTwice && error == 400, "error " + error);
            T.Check("background io: a second Begin is harmless and End leaves the mode", again && off);
            T.Check("background io: Windows confirms the thread left background mode", leftMode && endError == 401, "error " + endError);
        }

        private static void MapBackgroundMeasure(Tree t)
        {
            TreeMeasurer.Job a = NewJob(t.A);
            TreeMeasurer.Run(new List<TreeMeasurer.Job>(new TreeMeasurer.Job[] { a }), null, null, CancellationToken.None, true);
            T.Eq("background walk: same total as the normal walk", Tree.ABytes, a.Bytes);
        }

        // ---------- обход в фоне: итоги, ссылки, имена-ловушки ----------
        private static void MapCrawl(Tree t)
        {
            using (VolumeMaps maps = VolumeMaps.ForRoots(t.Root))
            {
                VolumeMap map = maps.For(t.Root);
                T.Check("map: a path under the root gets a map", map != null);
                T.Check("map: a path outside the root gets none", maps.For(t.Root + "-other") == null && maps.For(@"Q:\elsewhere") == null);
                if (map == null) return;
                bool done = WaitFor(delegate { return map.IsComplete; }, MapWaitMs);
                T.Check("map: the crawl finishes", done);
                if (!done) return;

                MapEntry[] e = map.Read(t.Root, new string[] { "a", "b", "link", "nope" });
                T.Check("map: folder a is complete", e[0].Found && e[0].Complete);
                T.Eq("map: folder a total", Tree.ABytes, e[0].Stats.Bytes);
                T.Eq("map: files are counted through subfolders", 2L, e[0].Stats.Files);
                T.Eq("map: empty folder b", 0L, e[1].Stats.Bytes);
                T.Check("map: an unknown name is not found", !e[3].Found);
                if (t.BadDir != null)
                    T.Check("map: a folder named 'x. ' makes a a lower bound", e[0].Stats.Partial, "dirs " + e[0].Stats.Directories);
                if (t.HasLink)
                    T.Check("map: the junction is a leaf with no bytes", e[2].Found && e[2].Complete && e[2].Stats.Bytes == 0, e[2].Stats.Bytes + " B");
                T.Eq("map: the root total counts the junction target once", Tree.ABytes + Tree.CBytes + Tree.HiddenBytes, map.RootStats.Bytes);
                T.Check("map: a junction is not entered", map.Read(t.Link, new string[] { "sub" })[0].Found == false);
            }
        }

        // ---------- изменения подхватываются без нового обхода ----------
        private static void MapLive()
        {
            string root = Fx.MakeDir(Fx.Root, "fs-map-live");
            string x = Fx.MakeDir(root, "x");
            string y = Fx.MakeDir(x, "y");
            string z = Fx.MakeDir(y, "z");
            Fx.MakeFile(Path.Combine(z, "base.bin"), 300);
            Fx.MakeDir(root, "gone");
            using (VolumeMaps maps = VolumeMaps.ForRoots(root))
            {
                VolumeMap map = maps.For(root);
                if (!WaitFor(delegate { return map.IsComplete; }, MapWaitMs))
                {
                    T.Check("live map: the crawl finishes", false);
                    return;
                }
                T.Eq("live map: initial total", 300L, ReadOne(map, root, "x").Stats.Bytes);
                long listed = map.Listings;

                Fx.MakeFile(Path.Combine(z, "new.bin"), 500);
                bool grew = WaitFor(delegate { MapEntry m = ReadOne(map, root, "x"); return m.Complete && m.Stats.Bytes == 800; }, MapWaitMs);
                T.Check("live map: a file added three levels down reaches the top folder", grew, ReadOne(map, root, "x").Stats.Bytes + " B");
                T.Check("live map: and only the changed folder was read again", map.Listings - listed <= 2, (map.Listings - listed) + " listings");

                string w = Path.Combine(x, "w");
                Directory.Move(y, w);
                bool moved = WaitFor(delegate
                {
                    MapEntry[] e = map.Read(x, new string[] { "y", "w" });
                    return !e[0].Found && e[1].Found && e[1].Complete && e[1].Stats.Bytes == 800;
                }, MapWaitMs);
                T.Check("live map: a renamed folder keeps its subtree under the new name", moved);
                T.Eq("live map: a rename does not change the parent", 800L, ReadOne(map, root, "x").Stats.Bytes);
                T.Check("live map: the moved subtree is still addressable", ReadOne(map, w, "z").Stats.Bytes == 800);

                File.Delete(Path.Combine(Path.Combine(w, "z"), "new.bin"));
                bool shrank = WaitFor(delegate { MapEntry m = ReadOne(map, root, "x"); return m.Complete && m.Stats.Bytes == 300; }, MapWaitMs);
                T.Check("live map: a deleted file leaves the totals", shrank, ReadOne(map, root, "x").Stats.Bytes + " B");

                Directory.Delete(Path.Combine(root, "gone"));
                bool removed = WaitFor(delegate { return !ReadOne(map, root, "gone").Found; }, MapWaitMs);
                T.Check("live map: a deleted folder leaves the map", removed);
                T.Eq("live map: root total after the changes", 300L, map.RootStats.Bytes);

                // Переполнение: где изменения — неизвестно, перепроверяется всё, прежние числа остаются на виду.
                long before = map.Listings;
                map.OverflowForTest();
                MapEntry kept = ReadOne(map, root, "x");
                T.Check("overflow: the numbers stay visible while the map is rechecked", kept.Found && kept.Stats.Bytes == 300, kept.Stats.Bytes + " B");
                bool rechecked = WaitFor(delegate { return map.IsComplete && map.Listings - before >= 4; }, MapWaitMs);
                T.Check("overflow: every folder is read again and the map is complete", rechecked, (map.Listings - before) + " listings");
                T.Eq("overflow: same total after the recheck", 300L, map.RootStats.Bytes);
            }
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool MoveFileW(string from, string to);

        // ---------- переименование глубже 260 знаков: .NET бросает исключение в потоке наблюдателя, и процесс падает целиком ----------
        private static void MapLongRename()
        {
            string root = Fx.MakeDir(Fx.Root, "fs-map-long");
            string deep = root;
            for (int i = 0; i < 3; i++)
            {
                deep += "\\" + new string((char)('p' + i), 90);
                if (!Fx.MakeLongDir(deep)) { T.Skip("long rename", "the long folder was not created"); return; }
            }
            string was = deep + "\\was", now = deep + "\\now";
            if (!Fx.MakeLongDir(was) || !Fx.MakeLongFile(was + "\\f.bin", 100)) { T.Skip("long rename", "the long file was not created"); return; }
            using (VolumeMaps maps = VolumeMaps.ForRoots(root))
            {
                VolumeMap map = maps.For(root);
                if (!WaitFor(delegate { return map.IsComplete; }, MapWaitMs)) { T.Check("long rename: the crawl finishes", false); return; }
                T.Eq("long rename: the deep folder is counted", 100L, ReadOne(map, deep, "was").Stats.Bytes);
                T.Check("long rename: the folder is renamed on disk", MoveFileW(@"\\?\" + was, @"\\?\" + now));
                bool moved = WaitFor(delegate
                {
                    MapEntry[] e = map.Read(deep, new string[] { "was", "now" });
                    return !e[0].Found && e[1].Found && e[1].Complete && e[1].Stats.Bytes == 100;
                }, MapWaitMs);
                T.Check("long rename: the map follows a rename deeper than 260 characters", moved);
                T.Eq("long rename: the root total is the same", 100L, map.RootStats.Bytes);
            }
        }

        // ---------- файл появился, пока папку читали: прочитанное уже старое ----------
        private static void MapChangeWhileRead()
        {
            string root = Fx.MakeDir(Fx.Root, "fs-map-while");
            string late = Fx.MakeDir(root, "late");
            using (VolumeMap map = new VolumeMap(root, false))
            {
                int done = 0;
                map.AfterReadForTest = delegate(string path)
                {
                    if (!string.Equals(path, late, StringComparison.OrdinalIgnoreCase) || Interlocked.Exchange(ref done, 1) != 0) return;
                    Fx.MakeFile(Path.Combine(late, "one.bin"), 700);
                    Thread.Sleep(700);                    // наблюдатель успевает сообщить о файле до того, как чтение попадёт в карту
                };
                map.Start();
                Stopwatch clock = Stopwatch.StartNew();
                bool seen = WaitFor(delegate { MapEntry m = ReadOne(map, root, "late"); return m.Complete && m.Stats.Bytes == 700; }, 2 * MapWaitMs);
                T.Check("change while read: a file that came during the reading is counted", seen, ReadOne(map, root, "late").Stats.Bytes + " B");
                // Чтение заняло 0,7 с из-за «занятого диска»: 50 таких чтений — 35 с, а папка крошечная.
                T.Check("change while read: one slow reading does not put a small folder off for long", clock.ElapsedMilliseconds < 20000, clock.ElapsedMilliseconds + " ms");
            }
        }

        // ---------- весь диск заново — не чаще, чем позволяет цена такого прохода ----------
        // Было: каждое переполнение сразу начинало обход всего диска сначала. На диске C с 3,6 млн папок один проход
        // занимает полчаса, и проходы шли подряд: полпотока процессора постоянно (30.12.2026).
        private static void MapFullPassPause()
        {
            const int folders = 1500;
            string root = Fx.MakeDir(Fx.Root, "fs-map-pause");
            for (int i = 0; i < folders; i++) Directory.CreateDirectory(Path.Combine(root, "d" + i));
            using (VolumeMaps maps = VolumeMaps.ForRoots(root))
            {
                Stopwatch clock = Stopwatch.StartNew();
                VolumeMap map = maps.For(root);
                T.Eq("full pass: by default the pause is 50 passes long", 50, map.PassCostFactor);
                map.PassCostFactor = 5;                   // на занятом диске 50 проходов — минуты ожидания, а правило то же
                // Переполнения посреди первого прохода: он доходит до конца, а не начинается заново.
                bool caught = WaitFor(delegate { return map.Listings > 20 || map.IsComplete; }, MapWaitMs) && !map.IsComplete;
                for (int i = 0; i < 5; i++) { map.OverflowForTest(); Thread.Sleep(5); }
                if (!WaitFor(delegate { return map.IsComplete; }, MapWaitMs)) { T.Check("full pass: the crawl finishes", false); return; }
                long pass = clock.ElapsedMilliseconds;
                long first = map.Listings;
                if (!caught) T.Skip("full pass: an overflow in the middle", "the crawl was over before the first overflow");
                else T.Check("full pass: an overflow in the middle does not start the pass again", first <= folders + 20, first + " listings of " + (folders + 1) + " folders");

                long pause = map.FullPassPauseMs;
                T.Check("full pass: the pause after it is longer than the pass itself", pause > pass, pause + " ms after " + pass + " ms");
                for (int i = 0; i < 5; i++) { map.OverflowForTest(); Thread.Sleep((int)Math.Min(100, pause / 20)); }
                T.Check("full pass: overflows inside the pause do not read the disk again", map.Listings - first <= 20, (map.Listings - first) + " listings");
                T.Check("full pass: and the numbers stay ready", map.IsComplete);

                bool again = WaitFor(delegate { return map.Listings - first >= folders && map.IsComplete; }, (int)pause + MapWaitMs);
                T.Check("full pass: after the pause every folder is checked once", again && map.Listings - first <= folders + 50, (map.Listings - first) + " listings");

                // «Обновить» на корне — просьба человека: сразу, без паузы.
                long before = map.Listings;
                map.Verify(root);
                T.Check("full pass: «Обновить» does not wait for the pause", WaitFor(delegate { return map.Listings - before >= folders && map.IsComplete; }, MapWaitMs),
                        (map.Listings - before) + " listings");
            }
        }

        // ---------- поток изменений, пока карта занята: Windows хранит их в буфере наблюдателя ----------
        private static void MapWatcherRoom()
        {
            string root = Fx.MakeDir(Fx.Root, "fs-map-room");
            string busy = Fx.MakeDir(root, "busy");
            using (VolumeMaps maps = VolumeMaps.ForRoots(root))
            {
                VolumeMap map = maps.For(root);
                if (!WaitFor(delegate { return map.IsComplete; }, MapWaitMs)) { T.Check("watcher room: the crawl finishes", false); return; }
                string tail = new string('n', 100);
                map.HoldForTest(delegate { for (int i = 0; i < 1000; i++) File.WriteAllBytes(Path.Combine(busy, i + tail), new byte[] { 1 }); });
                bool counted = WaitFor(delegate { MapEntry m = ReadOne(map, root, "busy"); return m.Complete && m.Stats.Files == 1000; }, MapWaitMs);
                T.Check("watcher room: a burst of changes while the map is busy is counted", counted, ReadOne(map, root, "busy").Stats.Files + " files");
                T.Eq("watcher room: and nothing is lost, so the disk is not read anew", 0L, map.Overflows);
            }
        }

        // ---------- таблица диска, которую подставляет тест: прямое чтение требует прав администратора ----------
        private static NtfsVolumeIndex FakeTable(long bytes)
        {
            NtfsVolumeIndex.DirNode root = new NtfsVolumeIndex.DirNode();
            root.DirectBytes = root.TotalBytes = bytes;
            root.DirectFiles = root.TotalFiles = 1;
            Dictionary<uint, NtfsVolumeIndex.DirNode> dirs = new Dictionary<uint, NtfsVolumeIndex.DirNode>();
            dirs[5] = root;
            return new NtfsVolumeIndex('Q', dirs, 1);
        }

        // Памяти не хватило сейчас — это не навсегда: числа даёт обход, а таблица пробуется снова.
        private static void MapTableLater()
        {
            string root = Fx.MakeDir(Fx.Root, "fs-map-later");
            Fx.MakeFile(Path.Combine(root, "a.bin"), 300);
            using (VolumeMap map = new VolumeMap(root, true))
            {
                int asked = 0;
                bool room = false;
                map.TableRetry = map.TableGap = TimeSpan.FromMilliseconds(400);
                map.TableForTest = delegate
                {
                    Interlocked.Increment(ref asked);
                    if (!Volatile.Read(ref room)) throw new InsufficientMemoryException("not now");
                    return FakeTable(777);
                };
                map.Start();
                T.Check("table later: while memory is short the numbers come from a walk",
                        WaitFor(delegate { return map.IsComplete && map.RootStats.Bytes == 300; }, MapWaitMs) && !map.FromMft, map.RootStats.Bytes + " B");
                T.Check("table later: and the table is asked again", WaitFor(delegate { return Volatile.Read(ref asked) >= 3; }, MapWaitMs), asked + " times");
                Volatile.Write(ref room, true);
                T.Check("table later: with memory back the disk is read from the table",
                        WaitFor(delegate { return map.FromMft && map.RootStats.Bytes == 777; }, MapWaitMs) && map.Failure == null, map.RootStats.Bytes + " B, " + map.Failure);

                // Памяти не хватило для повторного чтения: прежние числа остаются, диск ради этого не обходится.
                Volatile.Write(ref room, false);
                int before = asked;
                long listed = map.Listings;
                map.OverflowForTest();
                bool tried = WaitFor(delegate { return Volatile.Read(ref asked) >= before + 2; }, MapWaitMs);
                T.Check("table later: a second reading without memory keeps the numbers and walks nothing",
                        tried && map.RootStats.Bytes == 777 && map.Listings == listed, asked - before + " tries, " + map.RootStats.Bytes + " B, " + (map.Listings - listed) + " listings");
                Volatile.Write(ref room, true);
                T.Check("table later: and it is read when memory is back", WaitFor(delegate { return map.Failure == null && map.IsComplete; }, MapWaitMs), map.Failure);
            }
        }

        // Таблица не читается совсем: место повторного чтения занимает обход, иначе потерянные изменения не посчитает никто.
        private static void MapTableBroken()
        {
            string root = Fx.MakeDir(Fx.Root, "fs-map-broken");
            Fx.MakeFile(Path.Combine(root, "a.bin"), 300);
            using (VolumeMap map = new VolumeMap(root, true))
            {
                int asked = 0;
                map.TableGap = TimeSpan.FromMilliseconds(200);
                map.TableForTest = delegate
                {
                    if (Interlocked.Increment(ref asked) > 1) throw new IOException("broken");
                    return FakeTable(777);
                };
                map.Start();
                if (!WaitFor(delegate { return map.FromMft && map.IsComplete; }, MapWaitMs)) { T.Check("table broken: the first reading works", false); return; }
                map.OverflowForTest();
                T.Check("table broken: after lost changes the disk is walked instead", WaitFor(delegate { return map.IsComplete && map.RootStats.Bytes == 300; }, MapWaitMs), map.RootStats.Bytes + " B");
                T.Eq("table broken: and the table is not asked again", 2, asked);
            }
        }

        // Обход закончился, пока таблица читалась зря: его конец всё равно отмечается, иначе следующий обход не начнётся никогда.
        private static void MapWalkEndsMeanwhile()
        {
            string root = Fx.MakeDir(Fx.Root, "fs-map-meanwhile");
            Fx.MakeFile(Path.Combine(root, "a.bin"), 300);
            using (ManualResetEvent reading = new ManualResetEvent(false))
            using (VolumeMap map = new VolumeMap(root, true))
            {
                int asked = 0;
                map.TableRetry = TimeSpan.FromMilliseconds(50);
                map.AfterReadForTest = delegate { reading.WaitOne(MapWaitMs); };
                map.TableForTest = delegate
                {
                    if (Interlocked.Increment(ref asked) == 2)
                    {
                        reading.Set();
                        WaitFor(delegate { return map.RootStats.Bytes == 300; }, MapWaitMs);
                        map.TableRetry = TimeSpan.FromHours(1);
                    }
                    throw new InsufficientMemoryException("not now");
                };
                map.Start();
                T.Check("walk meanwhile: its end is noted, so the pause before the next one is counted", WaitFor(delegate { return map.CompleteMs > 0; }, MapWaitMs) && asked == 2,
                        "asked " + asked + ", noted after " + map.CompleteMs + " ms");
            }
        }

        // ---------- предел быстрого чтения: диск C владельца перерос прежние 20 млн записей и навсегда ушёл в обход ----------
        private static void MapTableLimit()
        {
            const long gb = 1024L * 1024 * 1024;
            bool later;
            T.Check("table limit: 20.4 million records are read from the table", MftIndexBuilder.Refusal('C', 20406784, 16 * gb, out later) == null, MftIndexBuilder.Refusal('C', 20406784, 16 * gb, out later));
            T.Check("table limit: twice as many too", MftIndexBuilder.Refusal('C', 40000000, 16 * gb, out later) == null);
            T.Check("table limit: an empty table is refused", MftIndexBuilder.Refusal('C', 0, 16 * gb, out later) != null);
            T.Check("table limit: a table beyond any array is refused for good", MftIndexBuilder.Refusal('C', 3000000000, 1024 * gb, out later) != null && !later);
            T.Check("table limit: when memory is short the table waits, it is not given up", MftIndexBuilder.Refusal('C', 20406784, 1 * gb, out later) != null && later);
            T.Check("table limit: a small disk is read even then", MftIndexBuilder.Refusal('D', 1400000, 1 * gb, out later) == null);
        }

        // ---------- движок панели поверх карты ----------
        private static void MapEngine()
        {
            string root = Fx.MakeDir(Fx.Root, "fs-map-engine");
            string p = Fx.MakeDir(root, "p");
            Fx.MakeFile(Path.Combine(Fx.MakeDir(p, "q"), "one.bin"), 1000);
            Fx.MakeDir(root, "r");

            SynchronizationContext was = SynchronizationContext.Current;
            Pump pump = new Pump();
            SynchronizationContext.SetSynchronizationContext(pump);
            try
            {
                FsSettings settings = new FsSettings();
                settings.UseFastNtfsIndex = false;
                settings.ShowHidden = true;
                settings.Sort = SizeSortMode.SizeDescending;
                string store = Path.Combine(Fx.MakeDir(Fx.Root, "fs-map-store"), "sizes.json");
                ListingSnapshot last = null;
                using (SizeEngine engine = new SizeEngine(settings, store, VolumeMaps.ForRoots(root)))
                {
                    engine.RowsChanged += delegate(ListingSnapshot s) { if (string.Equals(s.Path, root, StringComparison.OrdinalIgnoreCase)) last = s; };
                    engine.ShowFolder(root);
                    bool ok = pump.RunUntil(delegate { return last != null && last.Final; }, MapWaitMs);
                    T.Check("map engine: a final snapshot arrives", ok);
                    if (!ok) return;
                    SizeRow row = Find(last, "p");
                    T.Eq("map engine: folder p", 1000L, row == null ? -1 : row.Bytes);
                    T.Check("map engine: the larger folder is first", last.Rows.Count > 0 && last.Rows[0].Name == "p");

                    // Без нового захода в папку: изменение внутри доходит до строки само.
                    Fx.MakeFile(Path.Combine(Path.Combine(p, "q"), "two.bin"), 4000);
                    bool updated = pump.RunUntil(delegate
                    {
                        SizeRow r = last == null ? null : Find(last, "p");
                        return r != null && last.Final && r.Bytes == 5000;
                    }, MapWaitMs);
                    SizeRow now = Find(last, "p");
                    T.Check("map engine: a change deep inside updates the shown row without re-navigation", updated, now == null ? "no row" : now.Bytes + " B");
                }
                SizeCacheStore reread = new SizeCacheStore(store);
                reread.Load();
                SizeCacheStore.Entry cached;
                T.Check("map engine: map numbers are remembered for the next start", reread.TryGet(p, out cached) && cached.Bytes == 5000,
                        "entries " + reread.Count);
            }
            finally { SynchronizationContext.SetSynchronizationContext(was); }
        }
    }
}
