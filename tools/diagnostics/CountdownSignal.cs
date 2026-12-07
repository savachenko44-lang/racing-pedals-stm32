using System;
using System.Collections.Generic;
using System.IO;
using System.Media;
using System.Runtime.InteropServices;

namespace RacingPedals.Diagnostics.Core
{
    public enum BeepKind { None, Tick, Go }

    // E13.3: идентичность звукового сигнала. Проверяется непосредственно перед
    // каждым Play (включая второй Play двойного сигнала), чтобы исключить
    // воспроизведение устаревшего сигнала предыдущей секунды/попытки/эпохи.
    public struct BeepToken
    {
        public int Epoch;
        public int Attempt;
        public int Second;
        public bool Go;
    }

    // Чистый детерминированный автомат обратного отсчёта. Не зависит от UI и
    // потоков, поэтому полностью тестируем.
    public sealed class CountdownSignal
    {
        int lastKey = int.MinValue;

        public void Reset() { lastKey = int.MinValue; }

        // Возвращает тип сигнала и (для Tick) актуальную целую секунду.
        public BeepKind Update(ExercisePhase phase, int attemptIndex, double countdownRemaining, out int second)
        {
            second = 0;
            if (phase == ExercisePhase.Countdown)
            {
                int sec = Math.Max(1, (int)Math.Ceiling(countdownRemaining));
                int key = (attemptIndex << 16) ^ (sec & 0xFFFF);
                if (key != lastKey)
                {
                    lastKey = key;
                    second = sec;
                    return BeepKind.Tick;
                }
                return BeepKind.None;
            }
            if (phase == ExercisePhase.Running)
            {
                int key = (attemptIndex << 16) ^ 0x40000000;
                if (key != lastKey)
                {
                    lastKey = key;
                    return BeepKind.Go;
                }
                return BeepKind.None;
            }
            // Prepare/Rest/Idle/Finished — сброс, чтобы следующий отсчёт снова звучал.
            lastKey = int.MinValue;
            return BeepKind.None;
        }

        // Актуальность сигнала: эпоха + фаза + попытка + секунда.
        public static bool IsCurrent(BeepToken token, int epoch, ExercisePhase phase, int attemptIndex, int currentSecond)
        {
            if (token.Epoch != epoch) return false;
            if (token.Go) return phase == ExercisePhase.Running && attemptIndex == token.Attempt;
            return phase == ExercisePhase.Countdown && attemptIndex == token.Attempt && currentSecond == token.Second;
        }
    }

    public interface IBeepPlayer
    {
        // frequencyHz — тон, durationMs — длительность.
        void Play(int frequencyHz, int durationMs);
    }

    // E13.3 rev.3: собственные короткие тональные сигналы, генерируемые в
    // памяти (PCM WAV), без системных звуков устройств и внешних файлов.
    public sealed class ToneBeepPlayer : IBeepPlayer
    {
        const int SampleRate = 44100;
        static readonly List<SoundPlayer> KeepAlive = new List<SoundPlayer>();
        static readonly object Sync = new object();

        public void Play(int frequencyHz, int durationMs)
        {
            try
            {
                MemoryStream stream = new MemoryStream(GenerateWav(frequencyHz, durationMs));
                SoundPlayer player = new SoundPlayer(stream);
                lock (Sync)
                {
                    KeepAlive.Add(player);
                    if (KeepAlive.Count > 64) KeepAlive.RemoveRange(0, KeepAlive.Count - 64);
                }
                player.Play();
            }
            catch { /* звук не должен ломать UI/измерения */ }
        }

        static byte[] GenerateWav(int frequencyHz, int durationMs)
        {
            int samples = SampleRate * durationMs / 1000;
            int dataSize = samples * 2;
            byte[] buffer = new byte[44 + dataSize];
            WriteAscii(buffer, 0, "RIFF");
            WriteInt32(buffer, 4, 36 + dataSize);
            WriteAscii(buffer, 8, "WAVE");
            WriteAscii(buffer, 12, "fmt ");
            WriteInt32(buffer, 16, 16);
            WriteInt16(buffer, 20, 1);              // PCM
            WriteInt16(buffer, 22, 1);              // mono
            WriteInt32(buffer, 24, SampleRate);
            WriteInt32(buffer, 28, SampleRate * 2); // byte rate
            WriteInt16(buffer, 32, 2);              // block align
            WriteInt16(buffer, 34, 16);             // bits
            WriteAscii(buffer, 36, "data");
            WriteInt32(buffer, 40, dataSize);
            int fade = Math.Max(1, SampleRate / 200); // 5 мс fade
            for (int i = 0; i < samples; i++)
            {
                double t = (double)i / SampleRate;
                double env = 1.0;
                if (i < fade) env = (double)i / fade;
                else if (i >= samples - fade) env = (double)(samples - i) / fade;
                short value = (short)(Math.Sin(2.0 * Math.PI * frequencyHz * t) * 8000.0 * env);
                buffer[44 + 2 * i] = (byte)(value & 0xff);
                buffer[45 + 2 * i] = (byte)((value >> 8) & 0xff);
            }
            return buffer;
        }

        static void WriteAscii(byte[] b, int o, string s)
        {
            for (int i = 0; i < s.Length; i++) b[o + i] = (byte)s[i];
        }

        static void WriteInt32(byte[] b, int o, int v)
        {
            b[o] = (byte)(v & 0xff); b[o + 1] = (byte)((v >> 8) & 0xff);
            b[o + 2] = (byte)((v >> 16) & 0xff); b[o + 3] = (byte)((v >> 24) & 0xff);
        }

        static void WriteInt16(byte[] b, int o, int v)
        {
            b[o] = (byte)(v & 0xff); b[o + 1] = (byte)((v >> 8) & 0xff);
        }
    }
}