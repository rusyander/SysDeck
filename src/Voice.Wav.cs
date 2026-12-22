// SysDeck — «Запись разговора»: дорожка WAV 16 кГц / моно / 24 бита (173 МБ в час). Не 16 бит: на многих устройствах звук колонок
// приходит уже после ползунка громкости Windows, и при тихих колонках от речи остались бы единицы отсчёта.
// Размеры в заголовке обновляются по ходу записи, а чтение верит длине файла: после сбоя или обрыва питания
// теряются секунды, а не разговор.
// Сборка: build.bat (csc.exe из .NET Framework 4.x компилирует все src\*.cs).

using System;
using System.IO;
using System.Text;

namespace SysDeck.Voice
{
    internal sealed class VoiceWavWriter : IDisposable
    {
        public const int Rate = 16000, HeaderBytes = 44, Bytes = 3;
        private FileStream _fs;
        private byte[] _buf = new byte[0];
        public long Frames { get; private set; }

        public VoiceWavWriter(string path)
        {
            _fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.Read, 1 << 16);
            WriteHeader(0);
            _fs.Flush();        // черновой текст открывает дорожку сразу: без заголовка она для него — чужой файл
        }

        public void Write(float[] mono, int offset, int count)
        {
            if (count <= 0) return;
            if (_buf.Length < count * Bytes) _buf = new byte[count * Bytes];
            for (int i = 0; i < count; i++)
            {
                int s = ToPcm(mono[offset + i]);
                _buf[Bytes * i] = (byte)s;
                _buf[Bytes * i + 1] = (byte)(s >> 8);
                _buf[Bytes * i + 2] = (byte)(s >> 16);
            }
            _fs.Write(_buf, 0, count * Bytes);
            Frames += count;
        }

        internal static int ToPcm(float v)
        {
            if (float.IsNaN(v)) return 0;
            double d = Math.Round(v * 8388607.0);
            return (int)(d > 8388607 ? 8388607 : d < -8388608 ? -8388608 : d);
        }

        // disk — вытолкнуть и кеш Windows: только так данные переживут пропажу питания.
        public void Flush(bool disk)
        {
            if (disk)
            {
                long end = _fs.Position;
                _fs.Position = 0;
                WriteHeader(Frames * Bytes);
                _fs.Position = end;
            }
            _fs.Flush(disk);
        }

        private void WriteHeader(long dataBytes)
        {
            uint n = (uint)Math.Min(dataBytes, uint.MaxValue - 36);
            byte[] h = new byte[HeaderBytes];
            Encoding.ASCII.GetBytes("RIFF", 0, 4, h, 0);
            Put(h, 4, n + 36);
            Encoding.ASCII.GetBytes("WAVEfmt ", 0, 8, h, 8);
            Put(h, 16, 16);
            h[20] = 1; h[22] = 1;               // PCM, один канал
            Put(h, 24, Rate);
            Put(h, 28, Rate * Bytes);
            h[32] = Bytes; h[34] = 8 * Bytes;
            Encoding.ASCII.GetBytes("data", 0, 4, h, 36);
            Put(h, 40, n);
            _fs.Write(h, 0, h.Length);
        }

        private static void Put(byte[] b, int at, uint v)
        {
            b[at] = (byte)v; b[at + 1] = (byte)(v >> 8); b[at + 2] = (byte)(v >> 16); b[at + 3] = (byte)(v >> 24);
        }

        public void Dispose()
        {
            if (_fs == null) return;
            try { Flush(true); }
            finally { _fs.Dispose(); _fs = null; }
        }
    }

    internal static class VoiceWav
    {
        // Сколько кадров в файле; читается и дорожка, которую прямо сейчас пишут. Чужой формат — исключение.
        internal static long Frames(string path)
        {
            int size;
            using (FileStream fs = Open(path, out size)) return (fs.Length - VoiceWavWriter.HeaderBytes) / size;
        }

        internal static float[] Read(string path, long from, long count)
        {
            int size;
            using (FileStream fs = Open(path, out size))
            {
                long have = (fs.Length - VoiceWavWriter.HeaderBytes) / size;
                count = Math.Max(0, Math.Min(count, have - from));
                float[] r = new float[count];
                fs.Position = VoiceWavWriter.HeaderBytes + from * size;
                byte[] buf = new byte[size << 15];
                long at = 0;
                int keep = 0;
                while (at < count)
                {
                    int n = fs.Read(buf, keep, (int)Math.Min(buf.Length - keep, (count - at) * size - keep));
                    if (n <= 0) break;
                    n += keep;
                    int i = 0;
                    if (size == 2) for (; i + 2 <= n; i += 2) r[at++] = (short)(buf[i] | buf[i + 1] << 8) / 32768f;
                    else for (; i + 3 <= n; i += 3) r[at++] = (buf[i] << 8 | buf[i + 1] << 16 | buf[i + 2] << 24) / 2147483648f;
                    keep = n - i;
                    for (int k = 0; k < keep; k++) buf[k] = buf[i + k];
                }
                return r;
            }
        }

        // size — байт на отсчёт: дорожки 24-битные, образец из комплекта 16-битный.
        private static FileStream Open(string path, out int size)
        {
            size = 0;
            FileStream fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16);
            bool ok = false;
            try
            {
                byte[] h = new byte[VoiceWavWriter.HeaderBytes];
                int got = 0, n;
                while (got < h.Length && (n = fs.Read(h, got, h.Length - got)) > 0) got += n;
                if (got < h.Length || Encoding.ASCII.GetString(h, 0, 4) != "RIFF" || Encoding.ASCII.GetString(h, 8, 8) != "WAVEfmt "
                    || h[20] != 1 || h[22] != 1 || BitConverter.ToInt32(h, 24) != VoiceWavWriter.Rate || h[34] != 16 && h[34] != 24
                    || Encoding.ASCII.GetString(h, 36, 4) != "data")
                    throw new InvalidDataException("not a 16 kHz mono PCM wav: " + Path.GetFileName(path));
                size = h[34] / 8;
                ok = true;
                return fs;
            }
            finally { if (!ok) fs.Dispose(); }
        }
    }

    // Во сколько раз поднять тихую дорожку, чтобы модели услышали речь: у начала тихой фразы они теряют слова.
    // Громкость берётся по самой громкой речи, а не средняя: в разговоре больше пауз, чем слов. Один множитель на всю
    // дорожку: сравнение громкости колонок и микрофона (эхо) от него не меняется.
    internal sealed class VoiceLevel
    {
        internal const double Target = 0.1, Silence = 0.00003;      // −20 дБ; ниже −90 дБ — не речь, а шум округления
        // Колонки без звука дают ровный ноль, поэтому поднимать можно сильно; у микрофона вместе с речью растёт шум комнаты.
        internal const double MostSystem = 1000, MostMic = 10;
        private const int Block = VoiceWavWriter.Rate / 10;
        private readonly int[] _db = new int[120];                  // сколько отрезков по 0,1 с звучали на −i дБ
        private readonly double _most;
        private int _blocks;

        public VoiceLevel(double most) { _most = most; }

        public void Add(float[] pcm, int offset, int count)
        {
            for (int at = offset; at + Block <= offset + count; at += Block)
            {
                double s = 0;
                for (int i = at; i < at + Block; i++) s += pcm[i] * pcm[i];
                s = Math.Sqrt(s / Block);
                if (s < Silence) continue;
                _db[Math.Max(0, Math.Min(_db.Length - 1, (int)(-20 * Math.Log10(s))))]++;
                _blocks++;
            }
        }

        public float Gain
        {
            get
            {
                // Несколько самых громких отрезков — щелчок или хлопок двери, а не голос.
                int skip = 3 + _blocks / 200;
                for (int i = 0; i < _db.Length; i++)
                    if ((skip -= _db[i]) < 0) return (float)Math.Max(1, Math.Min(_most, Target * Math.Pow(10, i / 20.0)));
                return 1;
            }
        }

        internal static float Of(string path, double most)
        {
            VoiceLevel l = new VoiceLevel(most);
            for (long at = 0; ; )
            {
                float[] pcm = VoiceWav.Read(path, at, 60 * VoiceWavWriter.Rate);
                if (pcm.Length == 0) return l.Gain;
                l.Add(pcm, 0, pcm.Length);
                at += pcm.Length;
            }
        }

        internal static float[] Raise(float[] pcm, float gain)
        {
            if (gain != 1) for (int i = 0; i < pcm.Length; i++) pcm[i] = Math.Max(-1f, Math.Min(1f, pcm[i] * gain));
            return pcm;
        }
    }
}
