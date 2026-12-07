using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using RacingPedals.Diagnostics.Core;
using RacingPedals.Diagnostics.UI;

namespace RacingPedals.Diagnostics.Tests
{
    public static class TestProgram
    {
        static int passed;
        static int failed;

        static void ReaderReconnectGate()
        {
            string baseData = "DATA ver=2.0.0 proto=2.0.0 zB=0 sB=2000 dB=0 cB=0 rawB=0 axB=0 rejB=0" +
                " zT=0 sT=2000 dT=0 cT=0 rawT=0 axT=0 rejT=0 validB=1 validT=1" +
                " customB=0,128,256,384,512,640,768,896,1023 customT=0,128,256,384,512,640,768,896,1023";
            string goodData = baseData + " calapi=1 saved=1 known=3 maxknown=1 gen=3 flash=0 rev=7 cs=1 szB=0 ssB=2000 szT=0 ssT=2000 axmax=65535";
            string bad1023 = baseData + " calapi=1 saved=1 known=3 maxknown=1 gen=3 flash=0 rev=7 cs=1 szB=0 ssB=2000 szT=0 ssT=2000 axmax=1023";
            string diag = "DIAG ch=B seq=1 t=10 raw=5 med=5 fil=5 hid=65535 valid=1 acc=1 mused=1 fused=1 drop=0 rev=7";
            string stat = "DIAGSTAT ch=B seq=2 t=20 valid=0 drop=0 noReady=0 perr=0 rej=0 v2i=1 maxgap=13 rev=7";
            ChannelStats[] st = { new ChannelStats(PedalChannel.Brake), new ChannelStats(PedalChannel.Throttle) };
            Stopwatch w = Stopwatch.StartNew();

            // 1) Совместимое подключение: DIAG/DIAGSTAT применяются после DATA.
            MemoryTransport t1 = new MemoryTransport("R1");
            TelemetryReader r1 = new TelemetryReader(t1, st);
            int cfg1 = 0, frames1 = 0;
            r1.ConfigReceived += c => cfg1++;
            r1.FrameReceived += f => frames1++;
            r1.AutoDiag = false;
            r1.Start();
            t1.Feed(goodData + "\n");
            w.Restart();
            while (cfg1 == 0 && w.Elapsed.TotalSeconds < 2) Thread.Sleep(5);
            Check(cfg1 == 1, "conn1: совместимый DATA");
            t1.Feed(diag + "\n");
            t1.Feed(stat + "\n");
            w.Restart();
            while (frames1 < 2 && w.Elapsed.TotalSeconds < 2) Thread.Sleep(5);
            Check(frames1 == 2 && st[0].Frames + st[1].Frames == 2, "conn1: DIAG/DIAGSTAT после DATA");
            t1.Disconnect();
            r1.Stop();
            t1.Dispose();

            // 2) Несовместимое подключение: DIAG/DIAGSTAT до DATA и после несовместимого DATA игнорируются.
            foreach (ChannelStats s in st) s.Reset();
            MemoryTransport t2 = new MemoryTransport("R2");
            TelemetryReader r2 = new TelemetryReader(t2, st);
            int cfg2 = 0, frames2 = 0;
            bool inc2 = false;
            r2.ConfigReceived += c => cfg2++;
            r2.FrameReceived += f => frames2++;
            r2.Incompatible += () => inc2 = true;
            r2.AutoDiag = false;
            r2.Start();
            t2.Feed(diag + "\n");
            t2.Feed(stat + "\n");
            Thread.Sleep(150);
            Check(frames2 == 0 && st[0].Frames + st[1].Frames == 0, "conn2: DIAG/DIAGSTAT до DATA игнорируются");
            t2.Feed(bad1023 + "\n");
            w.Restart();
            while (!inc2 && w.Elapsed.TotalSeconds < 2) Thread.Sleep(5);
            Check(inc2 && cfg2 == 0, "conn2: несовместимый DATA → Incompatible");
            t2.Feed(diag + "\n");
            t2.Feed(stat + "\n");
            Thread.Sleep(150);
            Check(frames2 == 0 && st[0].Frames + st[1].Frames == 0, "conn2: DIAG/DIAGSTAT после несовместимого DATA игнорируются");
            t2.Disconnect();
            r2.Stop();
            t2.Dispose();

            // 3) Восстановление: DIAG/DIAGSTAT до DATA игнорируются, после совместимого DATA применяются.
            foreach (ChannelStats s in st) s.Reset();
            MemoryTransport t3 = new MemoryTransport("R3");
            TelemetryReader r3 = new TelemetryReader(t3, st);
            int cfg3 = 0, frames3 = 0;
            r3.ConfigReceived += c => cfg3++;
            r3.FrameReceived += f => frames3++;
            r3.AutoDiag = false;
            r3.Start();
            t3.Feed(diag + "\n");
            t3.Feed(stat + "\n");
            Thread.Sleep(150);
            Check(frames3 == 0 && st[0].Frames + st[1].Frames == 0, "conn3: DIAG/DIAGSTAT до DATA игнорируются");
            t3.Feed(goodData + "\n");
            w.Restart();
            while (cfg3 == 0 && w.Elapsed.TotalSeconds < 2) Thread.Sleep(5);
            Check(cfg3 == 1, "conn3: восстановление после несовместимого подключения");
            t3.Feed(diag + "\n");
            t3.Feed(stat + "\n");
            w.Restart();
            while (frames3 < 2 && w.Elapsed.TotalSeconds < 2) Thread.Sleep(5);
            Check(frames3 == 2 && st[0].Frames + st[1].Frames == 2, "conn3: DIAG/DIAGSTAT после восстановления применяются");
            r3.Stop();
            t3.Dispose();
            Console.WriteLine("reconnect gate checks passed.");
        }

        static void ManualDiagOnGate()
        {
            MemoryTransport t = new MemoryTransport("MD");
            ChannelStats[] st = { new ChannelStats(PedalChannel.Brake), new ChannelStats(PedalChannel.Throttle) };
            TelemetryReader r = new TelemetryReader(t, st);
            int frames = 0;
            r.FrameReceived += f => frames++;
            r.AutoDiag = false;
            r.Start();
            r.BeginDiag(true);  // ручной DIAG ON до подтверждения совместимости
            t.Feed("DIAG ch=B seq=1 t=10 raw=5 med=5 fil=5 hid=65535 valid=1 acc=1 mused=1 fused=1 drop=0 rev=7\n");
            Thread.Sleep(150);
            Check(frames == 0, "ручной DIAG ON до совместимости не применяет DIAG");
            Check(!t.SentLines.Contains("DIAG ON"), "DIAG ON не отправляется до совместимого DATA");
            Check(ReaderPending(r) == 0, "заблокированный DIAG ON не создаёт pending/таймаут");
            // DIAG OFF не блокируется даже до совместимости.
            r.BeginDiag(false);
            Check(t.SentLines.Contains("DIAG OFF"), "DIAG OFF не блокируется");
            t.Feed(Program.SyntheticConfig().RawLine + "\n");
            Stopwatch w = Stopwatch.StartNew();
            while (frames == 0 && w.Elapsed.TotalSeconds < 2) Thread.Sleep(5);
            t.Feed("DIAG ch=B seq=2 t=20 raw=6 med=6 fil=6 hid=65535 valid=1 acc=1 mused=1 fused=1 drop=0 rev=7\n");
            w.Restart();
            while (frames == 0 && w.Elapsed.TotalSeconds < 2) Thread.Sleep(5);
            Check(frames > 0, "DIAG применяется после совместимого DATA");
            // После подтверждения ручной DIAG ON отправляется и создаёт pending.
            t.SentLines.Clear();
            r.BeginDiag(true);
            Check(t.SentLines.Contains("DIAG ON"), "DIAG ON отправляется после совместимого DATA");
            Check(ReaderPending(r) == 2, "DIAG ON создаёт pending только после совместимости");
            r.Stop();
            t.Dispose();
            Console.WriteLine("manual DIAG ON gate checks passed.");
        }

        static string WriteCsvWithConfig(string configRaw)
        {
            string path = TempCsv();
            using (StreamWriter w = new StreamWriter(path, false, new UTF8Encoding(false)))
            {
                w.WriteLine("# Racing Pedals Diagnostics CSV");
                w.WriteLine("# csv_format=1");
                if (configRaw != null)
                    w.WriteLine("# config_raw=" + Csv.Escape(configRaw));
                w.WriteLine("RECORD,CHANNEL,SEQ,DEVICE_T_MS,UNWRAPPED_T_MS,RAW,MEDIAN,FILTERED,HID_EST,VALID,ACC,MUSED,FUSED,DROP,MISSING_SINCE_PREV,HOST_TICKS,HOST_UTC");
                w.WriteLine("SAMPLE,B,1,10,10,5000,5000,5000,65535,1,1,1,1,0,0,1,2026-12-02 10:00:00.0000000Z");
            }
            return path;
        }

        static void CsvHidRangeDetection()
        {
            string baseData = "DATA ver=2.0.0 proto=2.0.0 zB=0 sB=2000 dB=0 cB=0 rawB=0 axB=0 rejB=0" +
                " zT=0 sT=2000 dT=0 cT=0 rawT=0 axT=0 rejT=0 validB=1 validT=1" +
                " customB=0,128,256,384,512,640,768,896,1023 customT=0,128,256,384,512,640,768,896,1023";
            string p16 = WriteCsvWithConfig(baseData + " axmax=65535");
            string p10 = WriteCsvWithConfig(baseData + " axmax=1023");
            string pMiss = WriteCsvWithConfig(null);
            string pCorr = WriteCsvWithConfig(baseData);
            string pUnsupported = WriteCsvWithConfig(baseData + " axmax=2048");
            string pMalformed = WriteCsvWithConfig(baseData + " axmax=abc");
            string pEmpty = WriteCsvWithConfig(baseData + " axmax=");
            string pConflict = WriteCsvWithConfig(baseData + " axmax=65535 axmax=1023");
            try
            {
                SessionData d16 = CsvPlayback.Load(p16);
                Check(!d16.Legacy10Bit && !d16.HidRangeUnknown, "16-битная запись определена");
                SessionData d10 = CsvPlayback.Load(p10);
                Check(d10.Legacy10Bit && !d10.HidRangeUnknown, "10-битная запись определена");
                SessionData dMiss = CsvPlayback.Load(pMiss);
                Check(dMiss.HidRangeUnknown && !dMiss.Legacy10Bit, "отсутствующие метаданные → Unknown");
                SessionData dCorr = CsvPlayback.Load(pCorr);
                Check(dCorr.HidRangeUnknown && !dCorr.Legacy10Bit, "повреждённые метаданные (нет axmax) → Unknown");
                foreach (string p in new[] { pUnsupported, pMalformed, pEmpty, pConflict })
                {
                    SessionData d = CsvPlayback.Load(p);
                    Check(d.HidRangeUnknown && !d.Legacy10Bit, "неподдерживаемое/пустое/конфликтующее axmax → Unknown");
                }
            }
            finally
            {
                TryDelete(p16); TryDelete(p10); TryDelete(pMiss); TryDelete(pCorr);
                TryDelete(pUnsupported); TryDelete(pMalformed); TryDelete(pEmpty); TryDelete(pConflict);
            }
            Console.WriteLine("csv hid range detection checks passed.");
        }

        static void CorruptDataResetsGate()
        {
            string good = Program.SyntheticConfig().RawLine;
            string corrupt = good.Replace("proto=2.0.0", "proto=2.0.0 proto=2.0.0");
            string diag = "DIAG ch=B seq=1 t=10 raw=5 med=5 fil=5 hid=65535 valid=1 acc=1 mused=1 fused=1 drop=0 rev=7";
            string stat = "DIAGSTAT ch=B seq=2 t=20 valid=0 drop=0 noReady=0 perr=0 rej=0 v2i=1 maxgap=13 rev=7";
            MemoryTransport t = new MemoryTransport("CD");
            ChannelStats[] st = { new ChannelStats(PedalChannel.Brake), new ChannelStats(PedalChannel.Throttle) };
            TelemetryReader r = new TelemetryReader(t, st);
            int cfg = 0, frames = 0;
            bool parseFailure = false;
            r.ConfigReceived += c => cfg++;
            r.FrameReceived += f => frames++;
            r.Failure += m => parseFailure = true;
            r.AutoDiag = false;
            r.Start();
            t.Feed(good + "\n");
            Stopwatch w = Stopwatch.StartNew();
            while (cfg == 0 && w.Elapsed.TotalSeconds < 2) Thread.Sleep(5);
            Check(cfg == 1, "совместимый DATA принят");
            t.Feed(corrupt + "\n");
            w.Restart();
            while (!parseFailure && w.Elapsed.TotalSeconds < 2) Thread.Sleep(5);
            Check(parseFailure, "повреждённый DATA → Failure");
            t.Feed(diag + "\n");
            t.Feed(stat + "\n");
            Thread.Sleep(150);
            Check(frames == 0 && st[0].Frames + st[1].Frames == 0,
                "DIAG/DIAGSTAT после повреждённого DATA игнорируются");
            t.Feed(good + "\n");
            w.Restart();
            while (cfg < 2 && w.Elapsed.TotalSeconds < 2) Thread.Sleep(5);
            Check(cfg == 2, "корректный DATA восстанавливает совместимость");
            t.Feed(diag + "\n");
            t.Feed(stat + "\n");
            w.Restart();
            while (frames < 2 && w.Elapsed.TotalSeconds < 2) Thread.Sleep(5);
            Check(frames == 2 && st[0].Frames + st[1].Frames == 2,
                "DIAG/DIAGSTAT после восстановления применяются");
            r.Stop();
            t.Dispose();
            Console.WriteLine("corrupt DATA gate checks passed.");
        }

        static void HidScaleSourceTransitions()
        {
            string baseData = "DATA ver=2.0.0 proto=2.0.0 zB=0 sB=2000 dB=0 cB=0 rawB=0 axB=0 rejB=0" +
                " zT=0 sT=2000 dT=0 cT=0 rawT=0 axT=0 rejT=0 validB=1 validT=1" +
                " customB=0,128,256,384,512,640,768,896,1023 customT=0,128,256,384,512,640,768,896,1023";
            using (var form = new MainForm())
            {
                System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.NonPublic |
                    System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public;
                var plots = (SignalPlot[])typeof(MainForm).GetField("plots", flags).GetValue(form);
                Action<int, bool, string> check = (max, valid, name) =>
                {
                    foreach (SignalPlot p in plots)
                        Check(p.HidMax == max && p.HidScaleValid == valid,
                            name + ": HidMax/HidScaleValid");
                };

                // Реальные пути открытия CSV (без физического COM).
                string p10 = WriteCsvWithConfig(baseData + " axmax=1023");
                string p16 = WriteCsvWithConfig(baseData + " axmax=65535");
                string pUnknown = WriteCsvWithConfig(baseData);
                try
                {
                    form.ApplyPlaybackConfig(CsvPlayback.Load(p10), p10);
                    check(1023, true, "10-bit CSV");
                    form.ApplyPlaybackConfig(CsvPlayback.Load(p16), p16);
                    check(65535, true, "16-bit CSV");
                    form.ApplyPlaybackConfig(CsvPlayback.Load(pUnknown), pUnknown);
                    check(65535, false, "Unknown CSV");
                }
                finally
                {
                    TryDelete(p10); TryDelete(p16); TryDelete(pUnknown);
                }

                // Live: реальный разбор совместимого DATA через mock-транспорт, без COM.
                MemoryTransport t = new MemoryTransport("LIVE");
                ChannelStats[] st = { new ChannelStats(PedalChannel.Brake), new ChannelStats(PedalChannel.Throttle) };
                TelemetryReader r = new TelemetryReader(t, st);
                DiagnosticsConfig received = null;
                r.ConfigReceived += c => received = c;
                r.AutoDiag = false;
                r.Start();
                t.Feed(baseData + " calapi=1 saved=1 known=3 maxknown=1 gen=3 flash=0 rev=7 cs=1 szB=0 ssB=2000 szT=0 ssT=2000 axmax=65535\n");
                Stopwatch w = Stopwatch.StartNew();
                while (received == null && w.Elapsed.TotalSeconds < 2) Thread.Sleep(5);
                Check(received != null, "live: совместимый DATA принят");
                form.ApplyLiveConfig(received);
                check(65535, true, "live");
                r.Stop();
                t.Dispose();

                // Синтетический режим — реальный путь загрузки снимка.
                form.LoadSyntheticSnapshot(20);
                check(65535, true, "synthetic");
            }
            Console.WriteLine("hid scale source transitions passed.");
        }

        public static int Main(string[] args)
        {
            if (args.Length > 0 && args[0] == "--long-recording")
            {
                int minutes = args.Length > 1 ? int.Parse(args[1], CultureInfo.InvariantCulture) : 10;
                return LongRecordingStress(minutes);
            }
            Run("Парсинг DIAG и DIAGSTAT", ParseDiagAndStat);
            Run("Повреждённые и неполные кадры", MalformedFrames);
            Run("E9.2: CFG <reason> совместим с DIAG-парсером", CfgLineParserCompatibility);
            Run("Независимость каналов", ChannelIndependence);
            Run("Пропуски seq и счётчик drop", MissingAndDrops);
            Run("Переполнение t и seq uint32_t", Wraparound);
            Run("Потеря валидности и отсутствие свежих измерений", ValidityAndStaleness);
            Run("Запись CSV, точность и повторное открытие", CsvRoundTrip);
            Run("Отключение и повторное подключение", Reconnect);
            Run("Синтетический поток 160 кадров/с", SyntheticHighRate);
            Run("Запись не зависит от обновления интерфейса", RecordingVersusUi);
            Run("Разделение расчётного и Windows HID", HostHidSeparation);
            Run("Управляемые упражнения и маркировка попыток", Exercises);
            Run("Прореживание только для отрисовки", PlotDecimation);
            Run("Проверка версии и конфигурации", ConfigCheck);
            Run("Регрессия: config принимает 16-битные точки кривой", ConfigAccepts16BitPoints);
            Run("Регрессия: ChannelStats выставляет host timestamps", HostTimestampsSetByProcess);
            Run("Регрессия: recorder Finish сохраняет всю очередь", RecorderFinishDrainsQueue);
            Run("Регрессия: общая шкала RAW/Median/Filtered", CommonRawMedianFilteredScale);
            Run("Регрессия: HID шкала 0..65535 фиксирована", HidScaleFixed);
            Run("Регрессия E10: axmax-гейт в TelemetryReader", ReaderAxmaxGate);
            Run("Регрессия E10: граничные значения оси 0..65535", AxisBoundaryValues);
            Run("Регрессия E10: старый 10-битный CSV не интерпретируется как 16-битный", LegacyCsvNotSilently16Bit);
            Run("Регрессия E10: фактическое переподключение и axmax-гейт", ReaderReconnectGate);
            Run("Регрессия E10: ручной DIAG ON до совместимости", ManualDiagOnGate);
            Run("Регрессия E10: определение разрядности CSV", CsvHidRangeDetection);
            Run("Регрессия E10: повреждённый DATA сбрасывает совместимость", CorruptDataResetsGate);
            Run("Регрессия E10: переходы источников шкалы HID", HidScaleSourceTransitions);
            Run("Регрессия: длительная синтетическая запись 160 кадров/с", LongSyntheticRecording);
            Run("Регрессия: таймаут завершения записи", RecorderFinishTimeout);
            Run("Регрессия: медленное завершение записи завершается корректно", RecorderSlowFinishCompletes);
            Run("Регрессия: ошибка записи не помечается как успешная", RecorderWriteErrorNotSuccess);
            Run("Регрессия: телеметрия без активной записи не вызывает ошибку", TelemetryWithoutRecording);
            Run("Регрессия: телеметрия во время запуска и остановки записи", TelemetryDuringRecordingStartStop);
            Run("Регрессия: графики продолжают отображаться после остановки записи", GraphsContinueAfterRecordingStop);

            Run("Regression: UI queue drain updates channel stats", UiQueueDrainUpdatesChannelStats);
            Run("Регрессия E5.3: HID_EST/WinHID в проценты 0..100", HidEstPercentConversion);
            Run("Регрессия E5.3: EVENT CSV UTF-8 без mojibake", CsvEventUtf8RoundTrip);
            Run("E5 fix: SlowBrakeRelease использует настраиваемый начальный процент", SlowBrakeReleaseConfigurableStart);
            Run("E5 fix: ReleaseWithHold подготовка, отсчёт, отпускание, удержание, отдых", ReleaseWithHoldFlow);
            Run("E5 fix: подготовка ждёт достижения и стабилизации начального значения", ReleasePrepareWaitsForStability);
            Run("E5 fix: отмена во время ожидания готовности", CancelDuringPrepare);
            Run("E5 fix: номер повторения после завершения не перепрыгивает", AttemptIndexAfterFinish);
            Run("E5 fix: все попытки сохраняют EVENT независимо от успеха", AllAttemptsSaveEvents);
            Run("E8.1: график авто-подгоняется при поступлении live-данных", PlotAutoFitOnLiveData);
            Run("E8.1: авто-follow продлевает диапазон при новых данных", PlotAutoFollowExtendsRange);
            Run("E8.1: Fit восстанавливает авто-follow после ручного зума", PlotFitRestoresAutoFollow);
            Run("E8.1: воспроизведение CSV показывает все 4 сигнала обоих каналов", CsvPlaybackShowsAllSignals);
            Run("E8.1: FastPressRelease перед стартом требует отпущенную педаль", FastPressReleaseCountdownTargetZero);
            Run("E8.1 UI: RangeText показывает относительное время в секундах", PlotRangeTextSeconds);
            Run("E8.1 UI: процентный режим нормализует по калибровке и HID 0..100", PlotPercentModeTransform);
            Run("E8.1 UI: BuildBuckets поддерживает преобразование значений", PlotBucketsWithValueSelector);
            Run("E8.1 CSV: калибровка восстанавливается из метаданных CSV", CsvPlaybackRestoresCalibration);
            Run("E8.1 CSV: без метаданных калибровки нет ложной нормализации", CsvPlaybackMissingCalibrationSafe);

            // E13.3
            Run("E14.2 R5: строгий снимок DATA и счётчики DIAGSTAT", StrictSnapshotR5);
            Run("E13.3: LiveConfigValidator полный/неполный DATA", LiveConfigValidatorTests);
            Run("E13.3: RecordingGate режимы и условия", RecordingGateTests);
            Run("E13.3: CountdownSignal автомат и IsCurrent", CountdownSignalTests);
            Run("E13.3: BeepPlayer отмена/Go/исключение", BeepPlayerTests);
            Run("E13.3: RecordingUi состояние кнопки/REC", RecordingUiStateTests);
            Run("E13.3: DataSourceMode источники", DataSourceModeTests);
            Run("E13.3: SessionGeneration устаревшие события", SessionGenerationTests);
            Run("E13.3: StartRecording production flow", StartRecordingFlowTests);
            Run("E13.3: ExistingFilePreserved при отказе", ExistingFilePreservedTests);
            Run("E13.3: StaleCallback игнорируется", StaleCallbackTests);
            Run("E13.3: CSV детерминизм и метаданные", CsvDeterministicMetadata);
            Run("E13.3 rev2: список результатов", ResultsListTests);
            Run("E13.3 rev2: отсчёт 3 и причина блокировки", CountdownDefaultAndBlockReasonTests);
            Run("E13.3 rev2: звук smoke", BeepPlayerSmokeTests);
            Run("E13.3 rev3: Playback→Live", PlaybackToLiveTests);
            Run("E13.3 rev3: таймер воспроизведения", PlaybackTimerTests);
            // E14.4
            Run("E14.4 DIA-01: инвалидация гейта и span", E14Dia01GateInvalidationAndSpan);
            Run("E14.4 DIA-02: один DIAG ON и rev-граница", E14Dia02SingleDiagOnAndRevBoundary);
            Run("E14.4 DIA-02: OpenCsv останавливает Synthetic", E14Dia02OpenCsvStopsSynthetic);
            Run("E14.4 DIA-03: reconnect guards", E14Dia03ReconnectGuards);
            Run("E14.4 DIA-06: .partial публикация", E14Dia06PartialPublication);
            Run("E14.4 DIA-06: async stop и silence-stop", E14Dia06AsyncStopAndSilence);
            Run("E14.4 DIA-05: строгий CSV и неполнота", E14Dia05CsvStrictIncomplete);
            Run("E14.4 DIA-05: playback по времени записи", E14Dia05PlaybackTiming);
            Run("E14.4 DIA-04: упражнения без ложного PASS", E14Dia04ExerciseGuards);
            Run("E14.4 DIA-08: симметрия подписки HID", E14Dia08HidSubscriptionSymmetry);
            Console.WriteLine();
            Console.WriteLine("Пройдено: " + passed + ", провалено: " + failed);
            return failed == 0 ? 0 : 1;
        }

        static void Run(string name, Action test)
        {
            try
            {
                test();
                passed++;
                Console.WriteLine("OK   " + name);
            }
            catch (Exception e)
            {
                failed++;
                Console.WriteLine("FAIL " + name + ": " + e.Message);
            }
        }

        static void Check(bool condition, string message)
        {
            if (!condition) throw new Exception(message);
        }

        // E10: fail-closed gate требует совместимый DATA (proto + axmax=65535) до DIAG.
        static void FeedCompatible(MemoryTransport transport)
        {
            transport.Feed(Program.SyntheticConfig().RawLine + "\n");
        }

        static int ReaderPending(TelemetryReader reader)
        {
            var field = typeof(TelemetryReader).GetField("pending",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
            return (int)field.GetValue(reader);
        }

        static void Equal(long expected, long actual, string message)
        {
            if (expected != actual)
                throw new Exception(message + ": ожидалось " + expected + ", получено " + actual);
        }

        static string TempCsv()
        {
            return Path.Combine(Path.GetTempPath(), "diag-tests-" + Guid.NewGuid().ToString("N") + ".csv");
        }

        static DiagFrame Parse(string line)
        {
            DiagFrame frame;
            string error;
            Check(DiagParser.TryParse(line, out frame, out error), "не разобран кадр: " + error);
            return frame;
        }

        static string Sample(char ch, uint seq, uint t, int raw, uint hid, bool valid, uint drop)
        {
            return "DIAG ch=" + ch + " seq=" + seq + " t=" + t + " raw=" + raw + " med=" + (raw + 1) +
                " fil=" + (raw + 2) + " hid=" + hid + " valid=" + (valid ? "1" : "0") +
                " acc=1 mused=1 fused=1 drop=" + drop + " rev=7";
        }

        static void ParseDiagAndStat()
        {
            DiagFrame sample = Parse("DIAG ch=B seq=37 t=1587 raw=4020 med=3010 fil=3002 hid=307 valid=1 acc=1 mused=1 fused=1 drop=2 rev=7");
            Equal(37, sample.Seq, "seq");
            Equal(1587, sample.TimestampMs, "t");
            Equal(4020, sample.Raw, "raw");
            Equal(3010, sample.Median, "med");
            Equal(3002, sample.Filtered, "fil");
            Equal(307, sample.Hid, "hid");
            Check(sample.Valid && sample.Accepted && sample.MedianUsed && sample.FilteredUsed, "флаги");
            Equal(2, sample.Drop, "drop");
            Check(sample.Channel == PedalChannel.Brake && sample.IsSample, "канал и вид");

            DiagFrame stat = Parse("DIAGSTAT ch=T seq=41 t=1600 valid=0 drop=2 noReady=0 perr=0 rej=0 v2i=1 maxgap=13 rev=7");
            Check(stat.Kind == FrameKind.ValidityLoss && !stat.Valid, "DIAGSTAT");
            Check(stat.Channel == PedalChannel.Throttle, "канал DIAGSTAT");
            Equal(41, stat.Seq, "seq статуса");
            Equal(0, stat.Raw, "у статуса нет RAW");
        }

        static void MalformedFrames()
        {
            string[] bad = {
                "DIAG ch=B seq=1 t=2 raw=3 med=3 fil=3 hid=0 valid=1 acc=1 mused=1 drop=0 rev=7",
                "DIAG ch=B seq=1 t=2 raw=3 med=3 fil=3 hid=0 valid=1 acc=1 mused=1 fused=2 drop=0 rev=7",
                "DIAG ch=X seq=1 t=2 raw=3 med=3 fil=3 hid=0 valid=1 acc=1 mused=1 fused=1 drop=0 rev=7",
                "DIAG ch=B seq=1 t=2 raw=3 med=3 fil=3 hid=0 valid=1 acc=1 mused=1 fused=1 drop=0 drop=1 rev=7",
                "DIAGSTAT ch=T seq=1 t=2 raw=0 valid=0 drop=0"
            };
            foreach (string line in bad)
            {
                DiagFrame frame;
                string error;
                Check(!DiagParser.TryParse(line, out frame, out error), "должен быть отклонён: " + line);
            }
            DiagFrame ignored;
            string ignoredError;
            Check(!DiagParser.TryParse("DATA ver=2.0.0 proto=2.0.0", out ignored, out ignoredError), "DATA не диагностика");

            MemoryTransport transport = new MemoryTransport("TEST");
            int received = 0;
            string malformed = "";
            TelemetryReader reader = new TelemetryReader(transport,
                new[] { new ChannelStats(PedalChannel.Brake), new ChannelStats(PedalChannel.Throttle) });
            reader.FrameReceived += f => received++;
            reader.MalformedLine += m => malformed += m + "|";
            reader.Start();
            FeedCompatible(transport);
            transport.Feed("DIAG ch=B seq=1 t=10 raw=5 med=5 fil=5 hid=0 valid=1 acc=1 mused=0 fused=0 drop=0 rev=7");
            Thread.Sleep(50);
            Equal(0, received, "неполная строка не принимается");
            transport.Feed("\n");
            for (int wait = 0; wait < 200 && received < 1; wait += 10) Thread.Sleep(10);
            Equal(1, received, "строка после \\n принимается");
            transport.Feed("MUMBO JUMBO\n");
            for (int wait = 0; wait < 200 && received != 1; wait += 10) Thread.Sleep(10);
            Equal(1, received, "неизвестная строка игнорируется");
            reader.Stop();
            transport.Dispose();
        }

        static void CfgLineParserCompatibility()
        {
            // E9.2 (H5): CFG <reason> не должен классифицироваться как DIAG/DATA.
            Check(!DiagParser.IsDiagnosticLine("CFG Empty"), "CFG не DIAG-строка");
            Check(!DiagParser.IsDiagnosticLine("CFG Corrupted"), "CFG Corrupted не DIAG-строка");
            DiagFrame frame;
            string error;
            Check(!DiagParser.TryParse("CFG Empty", out frame, out error), "CFG не парсится как кадр");
            DiagnosticsConfig cfg;
            string cfgError;
            Check(!DiagnosticsConfig.TryParse("CFG Empty", out cfg, out cfgError), "CFG не DATA");

            MemoryTransport transport = new MemoryTransport("TEST");
            int other = 0, malformed = 0, failure = 0;
            TelemetryReader reader = new TelemetryReader(transport,
                new[] { new ChannelStats(PedalChannel.Brake), new ChannelStats(PedalChannel.Throttle) });
            reader.OtherLine += l => other++;
            reader.MalformedLine += m => malformed++;
            reader.Failure += f => failure++;
            reader.Start();
            FeedCompatible(transport);
            transport.Feed("CFG Empty\n");
            transport.Feed("CFG Incompatible\n");
            for (int wait = 0; wait < 300 && other < 2; wait += 10) Thread.Sleep(10);
            Equal(2, other, "CFG строки попадают в OtherLine");
            Equal(0, malformed, "CFG не вызывает MalformedLine");
            Equal(0, failure, "CFG не вызывает Failure");
            reader.Stop();
            transport.Dispose();
        }

        static void ChannelIndependence()
        {
            MemoryTransport transport = new MemoryTransport("TEST");
            ChannelStats[] stats = { new ChannelStats(PedalChannel.Brake), new ChannelStats(PedalChannel.Throttle) };
            TelemetryReader reader = new TelemetryReader(transport, stats);
            reader.Start();
            FeedCompatible(transport);
            transport.Feed(Sample('B', 1, 100, -10, 0, true, 0) + "\n");
            transport.Feed(Sample('T', 7, 110, 20, 1, true, 0) + "\n");
            transport.Feed(Sample('B', 2, 112, -11, 0, true, 0) + "\n");
            Thread.Sleep(120);
            Equal(2, stats[0].MeasurementFrames, "измерения B");
            Equal(1, stats[1].MeasurementFrames, "измерения T");
            Equal(2, stats[0].LastSeq, "последний seq B");
            Equal(7, stats[1].LastSeq, "последний seq T");
            Equal(0, stats[0].MissingMeasurements, "пропуски B");
            Equal(0, stats[1].MissingMeasurements, "пропуски T");
            reader.Stop();
            transport.Dispose();
        }

        static void MissingAndDrops()
        {
            ChannelStats stats = new ChannelStats(PedalChannel.Brake);
            stats.Process(Parse(Sample('B', 1, 10, 0, 0, true, 0)), 1, DateTime.UtcNow);
            stats.Process(Parse(Sample('B', 4, 20, 0, 0, true, 2)), 2, DateTime.UtcNow);
            Equal(2, stats.MissingMeasurements, "пропущено seq 2 и 3");
            Equal(2, stats.ReportedDropTotal, "drop");
            stats.Process(Parse(Sample('B', 4, 21, 0, 0, true, 2)), 3, DateTime.UtcNow);
            Equal(1, stats.DuplicateFrames, "дубликат seq");
            stats.Process(Parse(Sample('B', 1, 22, 0, 0, true, 0)), 4, DateTime.UtcNow);
            Equal(1, stats.SequenceResets, "сброс нумерации после переподключения");
            Equal(1, stats.DropResets, "сброс drop");
        }

        static void Wraparound()
        {
            ChannelStats stats = new ChannelStats(PedalChannel.Brake);
            DiagFrame first = Parse(Sample('B', uint.MaxValue - 1, uint.MaxValue - 15, 0, 0, true, 0));
            DiagFrame second = Parse(Sample('B', 2, 16, 0, 0, true, 0));
            stats.Process(first, 1, DateTime.UtcNow);
            stats.Process(second, 2, DateTime.UtcNow);
            Equal(32, (long)(second.UnwrappedTimeMs - first.UnwrappedTimeMs), "приращение времени через wraparound");
            Equal(3, stats.MissingMeasurements, "пропуски при переводе seq через 0");
            Equal(0, stats.BackwardTimeJumps, "ложное определение backward jump");
            Equal(2, stats.LastSeq, "seq после переполнения");
        }

        static void ValidityAndStaleness()
        {
            ChannelStats stats = new ChannelStats(PedalChannel.Brake);
            ChannelSeries series = new ChannelSeries(PedalChannel.Brake);
            DiagFrame good = Parse(Sample('B', 1, 100, -500, 0, true, 0));
            long ticks = Stopwatch.GetTimestamp();
            stats.Process(good, ticks, DateTime.UtcNow);
            series.Add(good);
            Check(stats.Valid, "датчик валиден");
            Check(stats.HasFreshMeasurement(ticks), "свежее измерение есть");

            DiagFrame stat = Parse("DIAGSTAT ch=B seq=1 t=120 valid=0 drop=0 noReady=1 perr=0 rej=0 v2i=1 maxgap=200 rev=7");
            stats.Process(stat, ticks + Stopwatch.Frequency / 10, DateTime.UtcNow);
            series.Add(stat);
            Check(!stats.Valid, "валидность потеряна");
            Equal(1, series.Count, "DIAGSTAT не создаёт measurements");
            Equal(1, series.StatusCount, "DIAGSTAT сохранён отдельно");
            Equal(-500, series.Snapshot()[0].Raw, "RAW исходный, не нулевой");
            Check(!stats.HasFreshMeasurement(ticks + Stopwatch.Frequency), "нет свежих измерений через 1 с");

            ChannelStats idle = new ChannelStats(PedalChannel.Throttle);
            Check(!idle.HasFreshMeasurement(Stopwatch.GetTimestamp()), "нет данных — нет свежих измерений");
        }

        static void CsvRoundTrip()
        {
            string path = TempCsv();
            try
            {
                SessionInfo info = SessionInfo.Create("TEST", false);
                info.StartUtc = new DateTime(2026, 12, 2, 10, 30, 0, DateTimeKind.Utc);
                DiagnosticsConfig config = Program.SyntheticConfig();
                CsvRecorder recorder = new CsvRecorder(path, info, config);
                recorder.Start();
                DiagFrame extreme = Parse(Sample('B', uint.MaxValue, uint.MaxValue, int.MinValue, 65535, true, uint.MaxValue));
                extreme.Raw = int.MinValue;
                extreme.Median = int.MaxValue;
                extreme.Filtered = -1234567;
                extreme.UnwrappedTimeMs = ulong.MaxValue - 5;
                extreme.HostTicks = long.MaxValue - 10;
                extreme.HostUtc = new DateTime(2026, 12, 2, 11, 0, 0, DateTimeKind.Utc);
                recorder.EnqueueFrame(extreme);
                DiagFrame stat = Parse("DIAGSTAT ch=T seq=9 t=4294967295 valid=0 drop=3 noReady=0 perr=0 rej=0 v2i=0 maxgap=0 rev=7");
                stat.UnwrappedTimeMs = 4294967296UL;
                recorder.EnqueueFrame(stat);
                HostHidSample hid = new HostHidSample();
                hid.HostTicks = 123456789;
                hid.HostUtc = new DateTime(2026, 12, 2, 11, 0, 1, DateTimeKind.Utc);
                hid.X = 321;
                hid.Y = 654;
                hid.Device = "SYNTHETIC";
                recorder.EnqueueHid(hid);
                recorder.EnqueueEvent(new LogEvent("тест, с запятой"));
                recorder.Finish();

                SessionData data = CsvPlayback.Load(path);
                Equal(2, data.Frames.Count, "число кадров");
                Equal(1, data.HidSamples.Count, "число HID-отсчётов");
                Equal(1, data.Events.Count, "число событий");
                DiagFrame loaded = data.Frames[0];
                Equal(int.MinValue, loaded.Raw, "точность RAW int32");
                Equal(int.MaxValue, loaded.Median, "точность MED");
                Equal(-1234567, loaded.Filtered, "точность FIL");
                Equal(uint.MaxValue, loaded.Seq, "точность seq uint32");
                Equal(uint.MaxValue, loaded.Drop, "точность drop uint32");
                Equal(unchecked((long)(ulong.MaxValue - 5)), (long)loaded.UnwrappedTimeMs, "unwrapped t");
                Equal(long.MaxValue - 10, loaded.HostTicks, "host ticks");
                Check(loaded.HostUtc == extreme.HostUtc, "host UTC");
                Check(data.Frames[1].Kind == FrameKind.ValidityLoss, "DIAGSTAT сохранён");
                Equal(321, data.HidSamples[0].X, "X Windows HID");
                Equal(654, data.HidSamples[0].Y, "Y Windows HID");
                Check(data.FirmwareVersion == "2.0.0" && data.ProtocolVersion == "2.0.0", "версии в CSV");
                Check(data.ConfigRaw.Contains("customB="), "конфигурация в CSV");
                Check(data.Get("session_synthetic") == "0", "сведения о сессии");
                Check(data.Get("total_missing_B") == "0", "счётчики пропусков в CSV");
            }
            finally
            {
                TryDelete(path);
            }
        }

        static void Reconnect()
        {
            MemoryTransport transport = new MemoryTransport("TEST");
            ChannelStats[] stats = { new ChannelStats(PedalChannel.Brake), new ChannelStats(PedalChannel.Throttle) };
            int disconnects = 0, frames = 0;
            TelemetryReader first = new TelemetryReader(transport, stats);
            first.FrameReceived += f => frames++;
            first.Disconnected += m => disconnects++;
            first.AutoDiag = false;
            first.Start();
            FeedCompatible(transport);
            transport.Feed(Sample('B', 1, 10, 1, 0, true, 0) + "\n");
            Thread.Sleep(60);
            transport.Disconnect();
            Thread.Sleep(120);
            Check(!first.IsRunning, "поток чтения остановлен после отключения");
            Equal(1, disconnects, "событие отключения");
            Equal(1, frames, "кадр до отключения сохранён");
            first.Stop();

            MemoryTransport again = new MemoryTransport("TEST-2");
            foreach (ChannelStats statsItem in stats) statsItem.Reset();
            TelemetryReader second = new TelemetryReader(again, stats);
            int reconnectedFrames = 0;
            second.FrameReceived += f => reconnectedFrames++;
            second.AutoDiag = false;
            second.Start();
            FeedCompatible(again);
            again.Feed("DIAG ch=B seq=1 t=100 raw=2 med=2 fil=2 hid=0 valid=1 acc=1 mused=0 fused=0 drop=0 rev=7\n");
            Thread.Sleep(80);
            Equal(1, reconnectedFrames, "кадр после повторного подключения");
            Equal(1, stats[0].MeasurementFrames, "счётчики после сброса");
            second.Stop();
            again.Dispose();
            transport.Dispose();
        }

        static void SyntheticHighRate()
        {
            MemoryTransport transport = new MemoryTransport("SYNTH");
            ChannelStats[] stats = { new ChannelStats(PedalChannel.Brake), new ChannelStats(PedalChannel.Throttle) };
            TelemetryReader reader = new TelemetryReader(transport, stats);
            int frames = 0;
            reader.FrameReceived += f => frames++;
            reader.AutoDiag = false;
            reader.Start();
            FeedCompatible(transport);
            Stopwatch watch = Stopwatch.StartNew();
            List<string> lines = SyntheticFeed.Generate(1600, 1, 1000, 6.25, 5, true);
            foreach (string line in lines) transport.Feed(line + "\n");
            while (frames < lines.Count && watch.Elapsed.TotalSeconds < 5) Thread.Sleep(5);
            watch.Stop();
            Equal(lines.Count, frames, "обработаны все кадры синтетического потока");
            Check(watch.Elapsed.TotalSeconds < 5, "поток обработан за приемлемое время");
            int expectedMeasurements = 0;
            foreach (string l in lines) if (l.StartsWith("DIAG ", StringComparison.Ordinal)) expectedMeasurements++;
            Equal(expectedMeasurements, stats[0].MeasurementFrames + stats[1].MeasurementFrames, "160 кадров/с: все измерения учтены");
            Equal(0, stats[0].MissingMeasurements + stats[1].MissingMeasurements, "синтетика без пропусков seq");
            reader.Stop();
            transport.Dispose();
        }

        static void RecordingVersusUi()
        {
            string path = TempCsv();
            try
            {
                SessionInfo info = SessionInfo.Create("TEST", true);
                CsvRecorder recorder = new CsvRecorder(path, info, Program.SyntheticConfig());
                recorder.Start();
                MemoryTransport transport = new MemoryTransport("SYNTH");
                ChannelStats[] stats = { new ChannelStats(PedalChannel.Brake), new ChannelStats(PedalChannel.Throttle) };
                ConcurrentQueueStub queue = new ConcurrentQueueStub();
                TelemetryReader reader = new TelemetryReader(transport, stats);
                reader.FrameReceived += f => { recorder.EnqueueFrame(f); queue.Enqueue(f); };
                reader.AutoDiag = false;
                reader.Start();
                FeedCompatible(transport);
                bool slowUiDone = false;
                Thread slowUi = new Thread(() =>
                {
                    while (!slowUiDone || queue.Count > 0)
                    {
                        Thread.Sleep(20);
                        while (queue.Count > 0) queue.Dequeue();
                    }
                });
                slowUi.IsBackground = true;
                slowUi.Start();
                List<string> lines = SyntheticFeed.Generate(160, 1, 1000, 6.25, 9, true);
                foreach (string line in lines) transport.Feed(line + "\n");
                int expected = 0;
                while (stats[0].Frames + stats[1].Frames < lines.Count)
                {
                    if (stats[0].Frames + stats[1].Frames >= lines.Count) break;
                    Thread.Sleep(5);
                }
                expected = stats[0].Frames + stats[1].Frames;
                slowUiDone = true;
                slowUi.Join(1000);
                reader.Stop();
                recorder.Finish();
                SessionData data = CsvPlayback.Load(path);
                Equal(expected, data.Frames.Count, "все кадры записаны независимо от медленного UI");
                Equal(lines.Count, data.Frames.Count, "синтетический поток полностью сохранён");
                transport.Dispose();
            }
            finally
            {
                TryDelete(path);
            }
        }

        sealed class ConcurrentQueueStub
        {
            readonly Queue<DiagFrame> items = new Queue<DiagFrame>();
            readonly object sync = new object();
            public void Enqueue(DiagFrame frame) { lock (sync) items.Enqueue(frame); }
            public int Count { get { lock (sync) return items.Count; } }
            public DiagFrame Dequeue() { lock (sync) return items.Dequeue(); }
        }

        static void HostHidSeparation()
        {
            string path = TempCsv();
            try
            {
                CsvRecorder recorder = new CsvRecorder(path, SessionInfo.Create("TEST", true), Program.SyntheticConfig());
                recorder.Start();
                ManualHidSource source = new ManualHidSource();
                source.SampleReceived += s => recorder.EnqueueHid(s);
                source.Start();
                source.Emit(111, 222, 987654321, new DateTime(2026, 12, 2, 9, 0, 0, DateTimeKind.Utc));
                DiagFrame frame = Parse(Sample('T', 5, 55, 100, 777, true, 0));
                recorder.EnqueueFrame(frame);
                source.Stop();
                recorder.Finish();
                SessionData data = CsvPlayback.Load(path);
                Equal(1, data.HidSamples.Count, "HID записан отдельно");
                Equal(111, data.HidSamples[0].X, "X из Windows");
                Equal(987654321L, data.HidSamples[0].HostTicks, "отдельная метка хоста");
                Equal(777, data.Frames[0].Hid, "расчётный hid не изменён");
                Check(data.Frames[0].Hid != data.HidSamples[0].Y, "значения не смешаны");
            }
            finally
            {
                TryDelete(path);
            }
        }

        static void Exercises()
        {
            ExerciseRunner runner = new ExerciseRunner();
            runner.Configure(ExerciseKind.HoldPercent, 1, 50, 2, 0, false, true, true);
            runner.Start();
            Check(runner.Phase == ExercisePhase.Running, "отсчёт 0 сразу запускает попытку");
            runner.Tick(50);
            Thread.Sleep(400);
            runner.Tick(10); // отклонение внутри окна попытки (E14.4 S5: после конца не учитывается)
            Thread.Sleep(800);
            runner.Tick(10);
            Equal(1, runner.Results.Count, "первая попытка завершена");
            Check(!runner.Results[0].Success, "попытка с отклонением помечена как неудачная");
            Check(runner.Phase == ExercisePhase.Rest, "пауза между попытками");
            Thread.Sleep(1100);
            runner.Tick(50);
            Thread.Sleep(400);
            runner.Tick(50); // точное значение внутри окна второй попытки
            Thread.Sleep(800);
            runner.Tick(50);
            Equal(2, runner.Results.Count, "вторая попытка завершена");
            Check(runner.Results[1].Success, "точная попытка успешна");
            Check(runner.Phase == ExercisePhase.Finished, "упражнение завершено");
            runner.Repeat();
            Equal(0, runner.Results.Count, "повтор очишает результаты");
        }

        static void PlotDecimation()
        {
            SamplePoint[] points = new SamplePoint[1000];
            for (int i = 0; i < points.Length; i++)
            {
                points[i] = new SamplePoint();
                points[i].TimeMs = (ulong)(i * 10);
                points[i].Raw = i == 500 ? 999999 : i;
                points[i].Median = i;
                points[i].Filtered = i;
                points[i].Hid = (uint)i;
            }
            DrawBucket[] buckets = PlotMath.BuildBuckets(points, SignalLine.Raw, 0, 9990, 100);
            Check(buckets.Length <= 100, "число bucket ограничено шириной графика");
            double max = 0;
            foreach (DrawBucket bucket in buckets) if (bucket.Max > max) max = bucket.Max;
            Equal(999999, (long)max, "выброс сохранён при прореживании");
            Equal(1000, points.Length, "исходные точки не изменены");
            Equal(999999, points[500].Raw, "значение RAW не изменено");
        }

        static void ConfigCheck()
        {
            DiagnosticsConfig config;
            string error;
            Check(DiagnosticsConfig.TryParse(Program.SyntheticConfig().RawLine, out config, out error), error);
            Check(config.ProtocolVersion == "2.0.0", "протокол 2.0.0");
            Equal(9, config.PointsB.Length, "девять точек кривой тормоза");
            Check(!DiagnosticsConfig.TryParse("DATA ver=2.0.0 proto=1.1", out config, out error), "неполный DATA");
        }

        static void ConfigAccepts16BitPoints()
        {
            DiagnosticsConfig config;
            string error;
            string data16 = "DATA ver=2.0.0 proto=2.0.0 zB=0 sB=2000 dB=0 cB=0 rawB=0 axB=0 rejB=0" +
                " zT=0 sT=2000 dT=0 cT=0 rawT=0 axT=0 rejT=0 validB=1 validT=1" +
                " customB=0,73,145,218,291,364,437,510,65535 customT=0,128,256,384,512,640,768,896,1023" +
                " axmax=65535";
            Check(DiagnosticsConfig.TryParse(data16, out config, out error), "16-битная точка кривой должна приниматься: " + error);
            Equal(65535, config.PointsB[8], "конечная точка 16-битной кривой");
            Equal(1023, config.PointsT[8], "низкое USER-значение сохраняется намеренно");
            string tooBig = data16.Replace("510,65535", "510,65536");
            Check(!DiagnosticsConfig.TryParse(tooBig, out config, out error), "значение 65536 должно отклоняться");
            Check(DiagnosticsConfig.TryParse(Program.SyntheticConfig().RawLine, out config, out error), "конфигурация должна парситься: " + error);
        }

        static void ReaderAxmaxGate()
        {
            string baseData = "DATA ver=2.0.0 proto=2.0.0 zB=0 sB=2000 dB=0 cB=0 rawB=0 axB=0 rejB=0" +
                " zT=0 sT=2000 dT=0 cT=0 rawT=0 axT=0 rejT=0 validB=1 validT=1" +
                " customB=0,128,256,384,512,640,768,896,1023 customT=0,128,256,384,512,640,768,896,1023";
            string goodData = baseData + " calapi=1 saved=1 known=3 maxknown=1 gen=3 flash=0 rev=7 cs=1 szB=0 ssB=2000 szT=0 ssT=2000 axmax=65535";
            string bad1023 = baseData + " calapi=1 saved=1 known=3 maxknown=1 gen=3 flash=0 rev=7 cs=1 szB=0 ssB=2000 szT=0 ssT=2000 axmax=1023";
            string badAbc = baseData + " calapi=1 saved=1 known=3 maxknown=1 gen=3 flash=0 rev=7 cs=1 szB=0 ssB=2000 szT=0 ssT=2000 axmax=abc";
            string diag = "DIAG ch=B seq=1 t=10 raw=5 med=5 fil=5 hid=65535 valid=1 acc=1 mused=1 fused=1 drop=0 rev=7";

            // 1) DIAG до DATA — игнорируется (fail-closed).
            {
                MemoryTransport t = new MemoryTransport("G0");
                ChannelStats[] st = { new ChannelStats(PedalChannel.Brake), new ChannelStats(PedalChannel.Throttle) };
                TelemetryReader r = new TelemetryReader(t, st);
                int frames = 0;
                r.FrameReceived += f => frames++;
                r.AutoDiag = false;
                r.Start();
                t.Feed(diag + "\n");
                Thread.Sleep(200);
                Check(frames == 0, "DIAG до DATA должен игнорироваться");
                Check(st[0].Frames + st[1].Frames == 0, "статистика пуста до DATA");
                Check(t.SentLines.Count == 0, "команды до DATA не отправляются");
                r.Stop();
                t.Dispose();
            }
            // 2) R5: валидное чужое axmax (1023) — Incompatible; отсутствующий/
            // нечисловой axmax или неполный снимок — ошибка формата (Failure,
            // GET-повтор в бюджете), DIAG в обоих случаях игнорируется.
            foreach (string bad in new[] { bad1023 })
            {
                MemoryTransport t = new MemoryTransport("GB");
                ChannelStats[] st = { new ChannelStats(PedalChannel.Brake), new ChannelStats(PedalChannel.Throttle) };
                TelemetryReader r = new TelemetryReader(t, st);
                bool inc = false;
                int configs = 0, frames = 0;
                r.Incompatible += () => inc = true;
                r.ConfigReceived += c => configs++;
                r.FrameReceived += f => frames++;
                r.AutoDiag = false;
                r.Start();
                t.Feed(bad + "\n");
                Stopwatch w = Stopwatch.StartNew();
                while (!inc && w.Elapsed.TotalSeconds < 2) Thread.Sleep(5);
                Check(inc, "несовместимый DATA → Incompatible");
                t.Feed(diag + "\n");
                Thread.Sleep(200);
                Check(configs == 0 && frames == 0, "нет config/frames при несовместимости");
                Check(st[0].Frames + st[1].Frames == 0, "статистика пуста при несовместимости");
                Check(t.SentLines.Count == 0, "нет команд при несовместимости");
                r.Stop();
                t.Dispose();
            }
            // 2b) R5: нет axmax / axmax=abc — ошибка формата, не Incompatible.
            foreach (string bad in new[] { baseData, badAbc })
            {
                MemoryTransport t = new MemoryTransport("GBF");
                ChannelStats[] st = { new ChannelStats(PedalChannel.Brake), new ChannelStats(PedalChannel.Throttle) };
                TelemetryReader r = new TelemetryReader(t, st);
                bool inc = false, fail = false;
                int configs = 0, frames = 0;
                r.Incompatible += () => inc = true;
                r.Failure += m => fail = true;
                r.ConfigReceived += c => configs++;
                r.FrameReceived += f => frames++;
                r.AutoDiag = false;
                r.Start();
                t.Feed(bad + "\n");
                Stopwatch w = Stopwatch.StartNew();
                while (!fail && w.Elapsed.TotalSeconds < 2) Thread.Sleep(5);
                Check(fail && !inc, "R5: повреждённый axmax/снимок → Failure, не Incompatible");
                t.Feed(diag + "\n");
                Thread.Sleep(200);
                Check(configs == 0 && frames == 0, "нет config/frames при ошибке формата");
                r.Stop();
                t.Dispose();
            }
            // 3) Совместимый DATA — ConfigReceived, DIAG применяется, autoDiag → DIAG ON.
            {
                MemoryTransport t = new MemoryTransport("GC");
                ChannelStats[] st = { new ChannelStats(PedalChannel.Brake), new ChannelStats(PedalChannel.Throttle) };
                TelemetryReader r = new TelemetryReader(t, st);
                int configs = 0, frames = 0;
                r.ConfigReceived += c => configs++;
                r.FrameReceived += f => frames++;
                r.AutoDiag = true;
                r.Start();
                t.Feed(goodData + "\n");
                Stopwatch w = Stopwatch.StartNew();
                while (configs == 0 && w.Elapsed.TotalSeconds < 2) Thread.Sleep(5);
                Check(configs == 1, "совместимый DATA → ConfigReceived");
                t.Feed(diag + "\n");
                w.Restart();
                while (frames == 0 && w.Elapsed.TotalSeconds < 2) Thread.Sleep(5);
                Check(frames > 0, "DIAG после совместимого DATA применяется");
                Check(t.SentLines.Contains("DIAG ON"), "autoDiag отправляет DIAG ON");
                r.Stop();
                t.Dispose();
            }
            // 4) Совместимое → несовместимое переподключение: compatible сбрасывается, DIAG игнорируется.
            {
                MemoryTransport t = new MemoryTransport("GR");
                ChannelStats[] st = { new ChannelStats(PedalChannel.Brake), new ChannelStats(PedalChannel.Throttle) };
                TelemetryReader r = new TelemetryReader(t, st);
                int configs = 0, frames = 0;
                bool inc = false;
                r.ConfigReceived += c => configs++;
                r.Incompatible += () => inc = true;
                r.FrameReceived += f => frames++;
                r.AutoDiag = false;
                r.Start();
                t.Feed(goodData + "\n");
                Stopwatch w = Stopwatch.StartNew();
                while (configs == 0 && w.Elapsed.TotalSeconds < 2) Thread.Sleep(5);
                Check(configs == 1, "первое совместимое подключение");
                int framesBefore = frames;
                t.Feed(bad1023 + "\n");
                w.Restart();
                while (!inc && w.Elapsed.TotalSeconds < 2) Thread.Sleep(5);
                Check(inc, "несовместимое переподключение → Incompatible");
                t.Feed(diag + "\n");
                Thread.Sleep(200);
                Check(frames == framesBefore, "DIAG после несовместимого переподключения игнорируется");
                r.Stop();
                t.Dispose();
            }
            Console.WriteLine("axmax gate checks passed.");
        }

        static void AxisBoundaryValues()
        {
            uint[] values = { 0, 1, 1023, 1024, 32767, 32768, 65534, 65535 };
            foreach (uint v in values)
                Check(Math.Abs(MainForm.HidEstToPercent((int)v) - v * 100.0 / 65535.0) < 1e-9, "HidEstPercent " + v);
            SignalPlot plot = new SignalPlot();
            plot.HidMax = 65535;
            plot.PercentMode = true;
            foreach (uint v in values)
            {
                SamplePoint p = new SamplePoint();
                p.Hid = v;
                Check(Math.Abs(plot.ValueFor(p, SignalLine.Hid) - v * 100.0 / 65535.0) < 1e-9, "plot HID " + v);
            }
            // E10: при неизвестной разрядности HID_EST не переводится в проценты молча.
            SignalPlot rawPlot = new SignalPlot();
            rawPlot.HidMax = 65535;
            rawPlot.HidScaleValid = false;
            SamplePoint rawPoint = new SamplePoint();
            rawPoint.Hid = 32768;
            Check(Math.Abs(rawPlot.ValueFor(rawPoint, SignalLine.Hid) - 32768.0) < 1e-9,
                "неизвестная шкала: возврат исходного HID");
            // Реальный диапазон отрисовки.
            double drawMin, drawMax;
            SignalPlot drawPlot = new SignalPlot();
            drawPlot.PercentMode = true;
            drawPlot.HidMax = 65535;
            drawPlot.HidScaleValid = true;
            Check(drawPlot.HidDrawInfo(out drawMin, out drawMax) && drawMin == 0 && drawMax == 100,
                "процентная шкала 0..100");
            drawPlot.HidScaleValid = false;
            Check(!drawPlot.HidDrawInfo(out drawMin, out drawMax),
                "неизвестная шкала: HID не рисуется даже на процентной шкале");
            drawPlot.PercentMode = false;
            drawPlot.HidMax = 1023;
            drawPlot.HidScaleValid = true;
            Check(drawPlot.HidDrawInfo(out drawMin, out drawMax) && drawMin == 0 && drawMax == 1023,
                "сырая шкала по HidMax");
            string path = TempCsv();
            try
            {
                CsvRecorder rec = new CsvRecorder(path, SessionInfo.Create("TEST", true), Program.SyntheticConfig());
                rec.Start();
                rec.EnqueueFrame(Parse(Sample('B', 1, 10, 5000, 65535, true, 0)));
                rec.Finish();
                SessionData data = CsvPlayback.Load(path);
                Equal(1, data.Frames.Count, "csv frame count");
                Equal(65535u, data.Frames[0].Hid, "HID 65535 preserved after CSV reopen");
                Check(!data.Legacy10Bit, "new CSV must not be legacy");
            }
            finally { TryDelete(path); }
            Console.WriteLine("axis boundary checks passed.");
        }

        static void LegacyCsvNotSilently16Bit()
        {
            string path = TempCsv();
            try
            {
                using (StreamWriter w = new StreamWriter(path, false, new UTF8Encoding(false)))
                {
                    w.WriteLine("# Racing Pedals Diagnostics CSV");
                    w.WriteLine("# csv_format=1");
                    w.WriteLine("# config_raw=" + Csv.Escape("DATA ver=2.0.0 proto=2.0.0 zB=0 sB=2000 dB=0 cB=0 rawB=0 axB=0 rejB=0" +
                        " zT=0 sT=2000 dT=0 cT=0 rawT=0 axT=0 rejT=0 validB=1 validT=1" +
                        " customB=0,128,256,384,512,639,767,895,1023 customT=0,128,256,384,512,639,767,895,1023"));
                    w.WriteLine("RECORD,CHANNEL,SEQ,DEVICE_T_MS,UNWRAPPED_T_MS,RAW,MEDIAN,FILTERED,HID_EST,VALID,ACC,MUSED,FUSED,DROP,MISSING_SINCE_PREV,HOST_TICKS,HOST_UTC");
                    w.WriteLine("SAMPLE,B,1,10,10,5000,5000,5000,1023,1,1,1,1,0,0,1,2026-12-02 10:00:00.0000000Z");
                }
                SessionData data = CsvPlayback.Load(path);
                Check(data.HidRangeUnknown && !data.Legacy10Bit,
                    "старый CSV без axmax → Unknown (не Legacy10Bit, без молчаливой трактовки)");
                SignalPlot plot = new SignalPlot();
                plot.HidMax = 65535;
                plot.HidScaleValid = !data.HidRangeUnknown;
                plot.PercentMode = true;
                SamplePoint p = new SamplePoint();
                p.Hid = data.Frames[0].Hid;
                Check(Math.Abs(plot.ValueFor(p, SignalLine.Hid) - 1023.0) < 1e-9,
                    "неизвестная разрядность: возврат исходного HID (не 1.56%)");
                // Явный axmax=1023 → Legacy10Bit, HID 1023 = 100%.
                string p10 = WriteCsvWithConfig("DATA ver=2.0.0 proto=2.0.0 zB=0 sB=2000 dB=0 cB=0 rawB=0 axB=0 rejB=0" +
                    " zT=0 sT=2000 dT=0 cT=0 rawT=0 axT=0 rejT=0 validB=1 validT=1" +
                    " customB=0,128,256,384,512,640,768,896,1023 customT=0,128,256,384,512,640,768,896,1023 axmax=1023");
                try
                {
                    SessionData d10 = CsvPlayback.Load(p10);
                    Check(d10.Legacy10Bit && !d10.HidRangeUnknown, "явный axmax=1023 → Legacy10Bit");
                    SignalPlot plot10 = new SignalPlot();
                    plot10.HidMax = 1023;
                    plot10.PercentMode = true;
                    SamplePoint q = new SamplePoint();
                    q.Hid = 1023;
                    Check(Math.Abs(plot10.ValueFor(q, SignalLine.Hid) - 100.0) < 1e-9,
                        "10-битный HID 1023 = 100%");
                }
                finally { TryDelete(p10); }
            }
            finally { TryDelete(path); }
            Console.WriteLine("legacy CSV checks passed.");
        }

        static void HostTimestampsSetByProcess()
        {
            ChannelStats stats = new ChannelStats(PedalChannel.Brake);
            DiagFrame frame = Parse(Sample('B', 1, 100, -10, 0, true, 0));
            long ticks = 123456789;
            DateTime utc = new DateTime(2026, 12, 2, 12, 0, 0, DateTimeKind.Utc);
            stats.Process(frame, ticks, utc);
            Equal(ticks, frame.HostTicks, "HostTicks должен выставляться в Process");
            Check(frame.HostUtc == utc, "HostUtc должен выставляться в Process");
        }

        static void RecorderFinishDrainsQueue()
        {
            string path = TempCsv();
            try
            {
                SessionInfo info = SessionInfo.Create("TEST", true);
                CsvRecorder recorder = new CsvRecorder(path, info, Program.SyntheticConfig());
                recorder.Start();
                for (int i = 0; i < 500; i++)
                {
                    DiagFrame f = Parse(Sample('B', (uint)(i + 1), (uint)(100 + i), i, (uint)(i % 1024), true, 0));
                    f.HostTicks = i + 1;
                    f.HostUtc = DateTime.UtcNow;
                    recorder.EnqueueFrame(f);
                }
                recorder.Finish();
                Check(string.IsNullOrEmpty(recorder.LastError), "ошибка записи: " + recorder.LastError);
                Equal(500, recorder.WrittenFrames, "все кадры записаны после Finish");
                SessionData data = CsvPlayback.Load(path);
                Equal(500, data.Frames.Count, "все кадры прочитаны обратно");
            }
            finally
            {
                TryDelete(path);
            }
        }

        static void CommonRawMedianFilteredScale()
        {
            SamplePoint[] points = new SamplePoint[3];
            for (int i = 0; i < 3; i++)
            {
                points[i] = new SamplePoint();
                points[i].TimeMs = (ulong)(i * 10);
                points[i].Raw = 1000 + i * 100;
                points[i].Median = 1100 + i * 100;
                points[i].Filtered = 1200 + i * 100;
                points[i].Hid = 500;
            }
            double minRaw, maxRaw, minMed, maxMed, minFil, maxFil;
            Check(PlotMath.GetRangeRaw(points, SignalLine.Raw, 0, 20, out minRaw, out maxRaw), "raw range");
            Check(PlotMath.GetRangeRaw(points, SignalLine.Median, 0, 20, out minMed, out maxMed), "median range");
            Check(PlotMath.GetRangeRaw(points, SignalLine.Filtered, 0, 20, out minFil, out maxFil), "filtered range");
            double commonMin = Math.Min(minRaw, Math.Min(minMed, minFil));
            double commonMax = Math.Max(maxRaw, Math.Max(maxMed, maxFil));
            Equal(1000, (long)commonMin, "общий минимум включает RAW");
            Equal(1400, (long)commonMax, "общий максимум включает Filtered");
            Check(commonMax != 65535, "общая шкала не должна схлопываться в HID-диапазон");
        }

        static void HidScaleFixed()
        {
            DiagFrame frame = Parse(Sample('B', 1, 10, 5000, 65535, true, 0));
            Equal(65535, frame.Hid, "HID максимум 65535 для E10");
            DiagFrame bad;
            string error;
            Check(!DiagParser.TryParse("DIAG ch=B seq=1 t=2 raw=3 med=3 fil=3 hid=65536 valid=1 acc=1 mused=1 fused=1 drop=0 rev=7", out bad, out error),
                "hid > 65535 должен отклоняться");
        }

        static void LongSyntheticRecording()
        {
            string path = TempCsv();
            try
            {
                SessionInfo info = SessionInfo.Create("SYNTH", true);
                CsvRecorder recorder = new CsvRecorder(path, info, Program.SyntheticConfig());
                recorder.Start();
                MemoryTransport transport = new MemoryTransport("SYNTH");
                ChannelStats[] stats = { new ChannelStats(PedalChannel.Brake), new ChannelStats(PedalChannel.Throttle) };
                TelemetryReader reader = new TelemetryReader(transport, stats);
                int frames = 0;
                reader.FrameReceived += f => { Interlocked.Increment(ref frames); recorder.EnqueueFrame(f); };
                reader.AutoDiag = false;
                reader.Start();
                FeedCompatible(transport);
                // 30 секунд * 80 измерений/канал = 2400 на канал, 4800 кадров суммарно
                List<string> lines = SyntheticFeed.Generate(2400, 1, 1000, 6.25, 17, true);
                foreach (string line in lines) transport.Feed(line + "\n");
                Stopwatch watch = Stopwatch.StartNew();
                while (frames < lines.Count && watch.Elapsed.TotalSeconds < 20) Thread.Sleep(10);
                reader.Stop();
                recorder.Finish();
                Equal(lines.Count, frames, "все кадры получены при длительной записи");
                Equal(0, recorder.DroppedItems, "очередь записи не должна терять элементы при 160 кадр/с");
                Check(string.IsNullOrEmpty(recorder.LastError), "ошибка записи: " + recorder.LastError);
                SessionData data = CsvPlayback.Load(path);
                Equal(lines.Count, data.Frames.Count, "длительная запись полностью читается обратно");
            }
            finally
            {
                TryDelete(path);
            }
        }

        static void RecorderFinishTimeout()
        {
            string path = TempCsv();
            try
            {
                SessionInfo info = SessionInfo.Create("TEST", true);
                CsvRecorder recorder = new CsvRecorder(path, info, Program.SyntheticConfig());
                recorder.WriteDelayMs = 100;
                recorder.Start();
                for (int i = 0; i < 10; i++)
                {
                    DiagFrame f = Parse(Sample('B', (uint)(i + 1), (uint)(100 + i), i, (uint)i, true, 0));
                    f.HostTicks = i + 1; f.HostUtc = DateTime.UtcNow;
                    recorder.EnqueueFrame(f);
                }
                bool ok = recorder.Finish(20);
                Check(!ok, "Finish должен вернуть false при таймауте");
                Check(recorder.FinishTimedOut, "должен быть установлен флаг таймаута");
                Check(recorder.IsFinishing, "writer не должен быть потерян при таймауте");
                Check(!string.IsNullOrEmpty(recorder.LastError), "должно быть явное сообщение об ошибке/таймауте");
                bool completed = recorder.WaitForFinish(5000);
                Check(completed, "после ожидания запись должна завершиться");
                Check(!recorder.IsFinishing, "после завершения IsFinishing=false");
                Check(recorder.IsCompleted, "запись должна быть завершена успешно");
                SessionData data = CsvPlayback.Load(path);
                Equal(10, data.Frames.Count, "все кадры должны быть сохранены после завершения");
            }
            finally { TryDelete(path); }
        }

        static void RecorderSlowFinishCompletes()
        {
            string path = TempCsv();
            try
            {
                SessionInfo info = SessionInfo.Create("TEST", true);
                CsvRecorder recorder = new CsvRecorder(path, info, Program.SyntheticConfig());
                recorder.WriteDelayMs = 20;
                recorder.Start();
                for (int i = 0; i < 20; i++)
                {
                    DiagFrame f = Parse(Sample('T', (uint)(i + 1), (uint)(200 + i), i, (uint)i, true, 0));
                    f.HostTicks = i + 1; f.HostUtc = DateTime.UtcNow;
                    recorder.EnqueueFrame(f);
                }
                bool ok = recorder.Finish(5000);
                Check(ok, "медленная запись должна корректно завершиться: " + recorder.LastError);
                Check(recorder.IsCompleted, "IsCompleted должен быть true");
                Equal(20, recorder.WrittenFrames, "все кадры записаны");
            }
            finally { TryDelete(path); }
        }

        static void RecorderWriteErrorNotSuccess()
        {
            string path = TempCsv();
            try
            {
                SessionInfo info = SessionInfo.Create("TEST", true);
                CsvRecorder recorder = new CsvRecorder(path, info, Program.SyntheticConfig());
                recorder.SimulateWriteError = true;
                recorder.Start();
                DiagFrame f = Parse(Sample('B', 1, 100, 10, 1, true, 0));
                f.HostTicks = 1; f.HostUtc = DateTime.UtcNow;
                recorder.EnqueueFrame(f);
                bool ok = recorder.Finish(5000);
                Check(!ok, "ошибка записи не должна помечаться как успешная");
                Check(!string.IsNullOrEmpty(recorder.LastError), "должна быть сохранена ошибка записи");
                Check(!recorder.IsCompleted, "IsCompleted не должен быть true при ошибке");
            }
            finally { TryDelete(path); }
        }

        static void TelemetryWithoutRecording()
        {
            // Регрессия E5.1: кадры телеметрии без активной записи не должны вызывать исключение/отключение.
            MemoryTransport transport = new MemoryTransport("TEST");
            ChannelStats[] stats = { new ChannelStats(PedalChannel.Brake), new ChannelStats(PedalChannel.Throttle) };
            TelemetryReader reader = new TelemetryReader(transport, stats);
            reader.AutoDiag = false;
            int received = 0;
            bool disconnected = false;
            string failure = null;
            reader.FrameReceived += f => { Interlocked.Increment(ref received); };
            reader.Disconnected += _ => disconnected = true;
            reader.Failure += m => failure = m;
            reader.Start();
            FeedCompatible(transport);
            try
            {
                List<string> lines = SyntheticFeed.Generate(40, 1, 1000, 6.25, 1, true);
                for (int i = 0; i < lines.Count; i++) transport.Feed(lines[i] + "\n");
                Stopwatch sw = Stopwatch.StartNew();
                while (received < lines.Count && sw.ElapsedMilliseconds < 5000) Thread.Sleep(10);
                Check(!disconnected, "телеметрия без записи не должна приводить к отключению: " + failure);
                Equal(lines.Count, received, "все кадры должны быть получены без активной записи");
                Check(string.IsNullOrEmpty(failure), "не должно быть ошибок обработчика: " + failure);
                Check(stats[0].HasSequence && stats[1].HasSequence, "статистика каналов должна обновляться");
            }
            finally
            {
                reader.Stop();
                transport.Dispose();
            }
        }

        static void TelemetryDuringRecordingStartStop()
        {
            // Регрессия E5.1: старт/остановка записи во время потока не должны ломать приём телеметрии.
            string path = TempCsv();
            MemoryTransport transport = new MemoryTransport("TEST");
            ChannelStats[] stats = { new ChannelStats(PedalChannel.Brake), new ChannelStats(PedalChannel.Throttle) };
            TelemetryReader reader = new TelemetryReader(transport, stats);
            reader.AutoDiag = false;
            int received = 0;
            bool disconnected = false;
            string failure = null;
            CsvRecorder rec = null;
            object recLock = new object();
            reader.FrameReceived += f =>
            {
                Interlocked.Increment(ref received);
                CsvRecorder r;
                lock (recLock) r = rec;
                if (r != null) r.EnqueueFrame(f);
            };
            reader.Disconnected += _ => disconnected = true;
            reader.Failure += m => failure = m;
            reader.Start();
            FeedCompatible(transport);
            try
            {
                SessionInfo info = SessionInfo.Create("TEST", true);
                List<string> lines = SyntheticFeed.Generate(120, 1, 1000, 6.25, 2, true); // 240 total
                int third = lines.Count / 3;

                for (int i = 0; i < third; i++) transport.Feed(lines[i] + "\n");
                Stopwatch sw = Stopwatch.StartNew();
                while (received < third - 10 && sw.ElapsedMilliseconds < 5000) Thread.Sleep(10);

                CsvRecorder r = new CsvRecorder(path, info, Program.SyntheticConfig());
                r.Start();
                lock (recLock) rec = r;

                for (int i = third; i < third * 2; i++) transport.Feed(lines[i] + "\n");
                sw.Restart();
                while (received < third * 2 - 10 && sw.ElapsedMilliseconds < 5000) Thread.Sleep(10);

                CsvRecorder r2;
                lock (recLock) r2 = rec;
                bool ok = r2.Finish(5000);
                Check(ok, "остановка записи должна быть успешной: " + r2.LastError);

                for (int i = third * 2; i < lines.Count; i++) transport.Feed(lines[i] + "\n");
                sw.Restart();
                while (received < lines.Count && sw.ElapsedMilliseconds < 5000) Thread.Sleep(10);

                Check(!disconnected, "не должно быть отключения при старте/остановке записи: " + failure);
                Equal(lines.Count, received, "все кадры должны быть получены");
                Check(string.IsNullOrEmpty(failure), "не должно быть ошибок обработчика: " + failure);
                Check(r2.WrittenFrames > 0, "часть кадров должна быть записана");
                Check(r2.WrittenFrames < lines.Count, "не все кадры должны быть записаны (часть до старта/после стопа)");
            }
            finally
            {
                reader.Stop();
                transport.Dispose();
                TryDelete(path);
            }
        }

        static void GraphsContinueAfterRecordingStop()
        {
            // Регрессия E5.1: графики должны продолжать обновляться после остановки записи.
            string path = TempCsv();
            try
            {
                SessionInfo info = SessionInfo.Create("TEST", true);
                CsvRecorder recorder = new CsvRecorder(path, info, Program.SyntheticConfig());
                recorder.Start();
                ChannelSeries series = new ChannelSeries(PedalChannel.Brake);
                List<string> lines = SyntheticFeed.Generate(20, 1, 1000, 6.25, 3, true);
                int split = 10;
                for (int i = 0; i < lines.Count; i++)
                {
                    DiagFrame f; string err;
                    if (!DiagParser.TryParse(lines[i], out f, out err)) continue;
                    f.HostTicks = i + 1; f.HostUtc = DateTime.UtcNow;
                    if (i < split) recorder.EnqueueFrame(f);
                    series.Add(f);
                    if (i == split - 1)
                    {
                        bool ok = recorder.Finish(5000);
                        Check(ok, "запись должна остановиться успешно: " + recorder.LastError);
                    }
                }
                SamplePoint[] pts = series.Snapshot();
                Equal(20, pts.Length, "график должен содержать все точки до и после остановки записи");
                Check(recorder.WrittenFrames > 0 && recorder.WrittenFrames <= split * 2, "в CSV должны быть только кадры периода записи");
            }
            finally { TryDelete(path); }
        }

        static void UiQueueDrainUpdatesChannelStats()
        {
            // Regression E5.1: frames received through UI queue must update ChannelStats,
            // otherwise GUI shows frames=0/rate=0/no fresh measurements while telemetry arrives.
            ChannelStats[] stats = { new ChannelStats(PedalChannel.Brake), new ChannelStats(PedalChannel.Throttle) };
            ChannelSeries[] series = { new ChannelSeries(PedalChannel.Brake), new ChannelSeries(PedalChannel.Throttle) };
            var queue = new System.Collections.Concurrent.ConcurrentQueue<DiagFrame>();
            long baseTicks = Stopwatch.GetTimestamp();
            DateTime baseUtc = DateTime.UtcNow;
            for (int i = 0; i < 20; i++)
            {
                DiagFrame b = Parse(Sample('B', (uint)(i + 1), (uint)(1000 + i * 10), 100000 + i, 0, true, 0));
                DiagFrame t = Parse(Sample('T', (uint)(i + 1), (uint)(1000 + i * 10), 200000 + i, 0, true, 0));
                queue.Enqueue(b);
                queue.Enqueue(t);
            }
            int processed = 0;
            DiagFrame frame;
            while (processed < 4000 && queue.TryDequeue(out frame))
            {
                int index = ChannelUtil.Index(frame.Channel);
                stats[index].Process(frame, baseTicks + processed + 1, baseUtc.AddMilliseconds(processed));
                series[index].Add(frame);
                processed++;
            }
            Equal(40, processed, "all queued frames must be processed");
            for (int i = 0; i < 2; i++)
            {
                Check(stats[i].Frames == 20, "ChannelStats.Frames must be updated from UI queue");
                Check(stats[i].MeasurementFrames == 20, "ChannelStats.MeasurementFrames must be updated");
                Check(stats[i].HasSequence && stats[i].LastSeq == 20, "LastSeq must be updated from UI queue");
                Check(stats[i].HasTime, "device time must be updated from UI queue");
                Check(stats[i].MissingMeasurements == 0, "no seq gaps expected");
                Check(series[i].Count == 20, "series must receive UI queue frames");
                Check(stats[i].HasFreshMeasurement(baseTicks + 10000), "fresh measurement must be detected");
            }
        }

        static void HidEstPercentConversion()
        {
            // Regression E5.3: HID_EST 0..65535 must map to 0..100% for exercises, not raw 65535%.
            Check(Math.Abs(MainForm.HidEstToPercent(0) - 0.0) < 0.001, "HID_EST 0 should be 0%");
            Check(Math.Abs(MainForm.HidEstToPercent(65535) - 100.0) < 0.001, "HID_EST 65535 should be 100%");
            double mid = MainForm.HidEstToPercent(32768);
            Check(mid > 49.0 && mid < 51.5, "HID_EST 32768 should be ~50%");
            Check(MainForm.HidEstToPercent(65535) <= 100.0, "HID_EST percent must not exceed 100");
            Check(Math.Abs(MainForm.WinHidToPercent(0) - 0.0) < 0.001, "WinHID 0 should be 0%");
            Check(Math.Abs(MainForm.WinHidToPercent(65535) - 100.0) < 0.001, "WinHID 65535 should be 100%");
            double wmid = MainForm.WinHidToPercent(32768);
            Check(wmid > 49.0 && wmid < 51.0, "WinHID midpoint should be ~50%");
        }

        static void CsvEventUtf8RoundTrip()
        {
            // Regression E5.3: EVENT messages with Cyrillic must be written/read as UTF-8 without mojibake.
            string path = TempCsv();
            try
            {
                SessionInfo info = SessionInfo.Create("TEST", false);
                CsvRecorder rec = new CsvRecorder(path, info, Program.SyntheticConfig());
                rec.Start();
                string msg = "Попытка 1 (тренировочная): успех, ср.ошибка=0.0%";
                rec.EnqueueEvent(new LogEvent(msg));
                // E14.4 S3: публикация требует ≥1 валидного SAMPLE рядом с EVENT.
                rec.EnqueueFrame(Parse(Sample('B', 1, 100, 5, 0, true, 0)));
                Check(rec.Finish(5000), "recorder finish failed: " + rec.LastError);
                byte[] bytes = File.ReadAllBytes(path);
                string asUtf8 = Encoding.UTF8.GetString(bytes);
                Check(asUtf8.IndexOf('\uFFFD') < 0, "CSV must not contain UTF-8 replacement chars");
                Check(asUtf8.Contains(msg), "CSV must contain original Cyrillic event text");
                SessionData data = CsvPlayback.Load(path);
                Check(data.Events.Count >= 1, "event must be loaded");
                Check(data.Events[0].Text == msg, "loaded event text must match original");
            }
            finally { TryDelete(path); }
        }


        static int LongRecordingStress(int minutes)
        {
            int framesPerChannel = minutes * 60 * 80;
            int expectedTotal = framesPerChannel * 2;
            string path = TempCsv();
            Console.WriteLine("Long recording: " + minutes + " min, " + expectedTotal + " frames target (160 fps total)");
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            long memBefore = Process.GetCurrentProcess().PrivateMemorySize64;
            try
            {
                SessionInfo info = SessionInfo.Create("SYNTH-LONG", true);
                CsvRecorder recorder = new CsvRecorder(path, info, Program.SyntheticConfig());
                recorder.Start();
                MemoryTransport transport = new MemoryTransport("SYNTH-LONG");
                ChannelStats[] stats = { new ChannelStats(PedalChannel.Brake), new ChannelStats(PedalChannel.Throttle) };
                TelemetryReader reader = new TelemetryReader(transport, stats);
                int received = 0;
                reader.FrameReceived += f => { Interlocked.Increment(ref received); recorder.EnqueueFrame(f); };
                reader.AutoDiag = false;
                reader.Start();
                FeedCompatible(transport);
                List<string> lines = SyntheticFeed.Generate(framesPerChannel, 1, 1000, 6.25, 31, true);
                long peakMem = memBefore;
                Stopwatch feedWatch = Stopwatch.StartNew();
                for (int i = 0; i < lines.Count; i++)
                {
                    transport.Feed(lines[i] + "\n");
                    if ((i % 5000) == 0)
                    {
                        long m = Process.GetCurrentProcess().PrivateMemorySize64;
                        if (m > peakMem) peakMem = m;
                    }
                }
                Stopwatch waitWatch = Stopwatch.StartNew();
                while (received < lines.Count && waitWatch.Elapsed.TotalSeconds < Math.Max(120, minutes * 30))
                {
                    Thread.Sleep(20);
                    if ((received % 10000) == 0)
                    {
                        long m = Process.GetCurrentProcess().PrivateMemorySize64;
                        if (m > peakMem) peakMem = m;
                    }
                }
                feedWatch.Stop();
                long memAfterFeed = Process.GetCurrentProcess().PrivateMemorySize64;
                if (memAfterFeed > peakMem) peakMem = memAfterFeed;
                reader.Stop();
                bool okFinish = recorder.Finish(60000);
                long memAfterFinish = Process.GetCurrentProcess().PrivateMemorySize64;
                if (memAfterFinish > peakMem) peakMem = memAfterFinish;
                SessionData data = CsvPlayback.Load(path);
                long memAfterLoad = Process.GetCurrentProcess().PrivateMemorySize64;
                if (memAfterLoad > peakMem) peakMem = memAfterLoad;
                FileInfo fi = new FileInfo(path);
                Console.WriteLine("Frames generated: " + lines.Count);
                Console.WriteLine("Frames received:  " + received);
                Console.WriteLine("Frames written:   " + recorder.WrittenFrames);
                Console.WriteLine("Frames in CSV:    " + data.Frames.Count);
                Console.WriteLine("Dropped queue:    " + recorder.DroppedItems);
                Console.WriteLine("Recorder error:   " + (recorder.LastError ?? ""));
                Console.WriteLine("Finish OK:        " + okFinish);
                Console.WriteLine("Missing B:        " + stats[0].MissingMeasurements);
                Console.WriteLine("Missing T:        " + stats[1].MissingMeasurements);
                Console.WriteLine("Drop reported B:  " + stats[0].ReportedDropTotal);
                Console.WriteLine("Drop reported T:  " + stats[1].ReportedDropTotal);
                Console.WriteLine("CSV size bytes:   " + (fi.Exists ? fi.Length : 0));
                Console.WriteLine("Mem before MB:    " + (memBefore / 1024 / 1024));
                Console.WriteLine("Mem peak MB:      " + (peakMem / 1024 / 1024));
                Console.WriteLine("Mem after load MB:" + (memAfterLoad / 1024 / 1024));
                bool ok = received == lines.Count && data.Frames.Count == lines.Count && recorder.DroppedItems == 0
                    && string.IsNullOrEmpty(recorder.LastError) && okFinish
                    && stats[0].MissingMeasurements == 0 && stats[1].MissingMeasurements == 0;
                Console.WriteLine(ok ? "RESULT: PASS" : "RESULT: FAIL");
                transport.Dispose();
                return ok ? 0 : 1;
            }
            finally
            {
                TryDelete(path);
            }
        }

        static void SlowBrakeReleaseConfigurableStart()
        {
            ExerciseRunner runner = new ExerciseRunner();
            runner.ConfigureReleaseWithHold(ExerciseKind.SlowBrakeRelease, 50, 0, 2, 0, 0.1,
                1, 0, false, true, true);
            runner.TolerancePercent = 2;
            runner.Start();
            Check(runner.Phase == ExercisePhase.Prepare, "SlowBrakeRelease должен начинаться с подготовки");
            Equal(50, (long)runner.StartPercent, "начальный процент");
            Equal(50, (long)runner.PrepareTargetPercent(), "цель подготовки");

            runner.Tick(50);
            Thread.Sleep(500);
            runner.Tick(50);
            Check(runner.Phase == ExercisePhase.Running, "после стабилизации должен начаться запуск");
            Check(Math.Abs(runner.TargetAt(0) - 50.0) < 0.001, "цель в начале должна быть 50%");
            Check(Math.Abs(runner.TargetAt(2.0) - 0.0) < 0.001, "цель в конце должна быть 0%");

            runner.Tick(50);
            Thread.Sleep(2100);
            runner.Tick(0);
            Equal(1, runner.Results.Count, "попытка должна завершиться");
            Check(runner.Phase == ExercisePhase.Finished, "упражнение должно завершиться");
        }

        static void ReleaseWithHoldFlow()
        {
            ExerciseRunner runner = new ExerciseRunner();
            runner.ConfigureReleaseWithHold(ExerciseKind.ReleaseWithHold, 10, 0, 1.0, 1.0, 0.2,
                1, 1, false, true, true);
            runner.TolerancePercent = 3;
            runner.Start();
            Check(runner.Phase == ExercisePhase.Prepare, "должна быть фаза подготовки");

            // Не готов - отсчёт не должен начаться
            runner.Tick(0);
            Thread.Sleep(500);
            runner.Tick(0);
            Check(runner.Phase == ExercisePhase.Prepare, "без достижения начальной позиции отсчёт не начинается");

            // Достигаем и стабилизируем
            runner.Tick(10);
            Thread.Sleep(450);
            runner.Tick(10);
            Check(runner.Phase == ExercisePhase.Countdown, "после стабилизации должен быть отсчёт");
            Thread.Sleep(1100);
            runner.Tick(10);
            Check(runner.Phase == ExercisePhase.Running, "после отсчёта должен быть запуск");

            Check(Math.Abs(runner.TargetAt(0) - 10.0) < 0.001, "начало отпускания = 10%");
            Check(Math.Abs(runner.TargetAt(0.5) - 5.0) < 0.2, "середина отпускания ~5%");
            Check(Math.Abs(runner.TargetAt(1.0) - 0.0) < 0.001, "конец отпускания = 0%");
            Check(Math.Abs(runner.TargetAt(1.5) - 0.0) < 0.001, "удержание = 0%");

            runner.Tick(10);
            Thread.Sleep(600);
            runner.Tick(5);
            Thread.Sleep(600);
            runner.Tick(0);
            Thread.Sleep(900);
            runner.Tick(0);
            Equal(1, runner.Results.Count, "попытка должна завершиться");
            Check(runner.Phase == ExercisePhase.Finished, "должно быть завершено");
        }

        static void ReleasePrepareWaitsForStability()
        {
            ExerciseRunner runner = new ExerciseRunner();
            runner.ConfigureReleaseWithHold(ExerciseKind.ReleaseWithHold, 20, 0, 1.0, 0.5, 0.1,
                1, 0, false, true, true);
            runner.TolerancePercent = 2;
            runner.Start();
            Check(runner.Phase == ExercisePhase.Prepare, "подготовка");

            runner.Tick(20);
            Thread.Sleep(200);
            runner.Tick(20); // частично стабилизировано
            Check(runner.Phase == ExercisePhase.Prepare, "слишком рано для старта");

            runner.Tick(10); // потеряли позицию - сброс стабилизации
            Thread.Sleep(150);
            runner.Tick(20);
            Thread.Sleep(150);
            runner.Tick(20);
            Check(runner.Phase == ExercisePhase.Prepare, "сброс стабилизации должен работать");

            runner.Tick(20);
            Thread.Sleep(450);
            runner.Tick(20);
            Check(runner.Phase == ExercisePhase.Running, "после повторной стабильной выдержки должен стартовать");
        }

        static void CancelDuringPrepare()
        {
            ExerciseRunner runner = new ExerciseRunner();
            runner.ConfigureReleaseWithHold(ExerciseKind.ReleaseWithHold, 10, 0, 1.0, 1.0, 0.1,
                2, 0, false, true, true);
            runner.Start();
            Check(runner.Phase == ExercisePhase.Prepare, "подготовка");
            bool cancelled = runner.Cancel();
            Check(cancelled, "отмена должна сработать");
            Check(runner.Phase == ExercisePhase.Idle, "после отмены фаза Idle");
            Equal(0, runner.Results.Count, "незавершённая попытка не должна сохраняться как результат");
        }

        static void AttemptIndexAfterFinish()
        {
            ExerciseRunner runner = new ExerciseRunner();
            runner.Configure(ExerciseKind.HoldPercent, 0.5, 50, 1, 0, false, true, true);
            runner.TolerancePercent = 100;
            runner.Start();
            Check(runner.AttemptIndex == 1, "во время попытки индекс 1");
            Thread.Sleep(600);
            runner.Tick(50);
            Check(runner.Phase == ExercisePhase.Finished, "должно завершиться");
            Check(runner.AttemptIndex == 1, "после завершения индекс не должен перепрыгивать");
            Equal(1, runner.AttemptCount, "всего 1 попытка");

            ExerciseRunner runner2 = new ExerciseRunner();
            runner2.Configure(ExerciseKind.HoldPercent, 0.5, 50, 2, 0, false, true, true);
            runner2.TolerancePercent = 100;
            runner2.Start();
            Thread.Sleep(600);
            runner2.Tick(50); // attempt 1 done -> Rest
            Thread.Sleep(1100); // rest
            runner2.Tick(50); // begin attempt 2
            Thread.Sleep(600);
            runner2.Tick(50); // attempt 2 done -> Finished
            Check(runner2.Phase == ExercisePhase.Finished, "две попытки завершены");
            Check(runner2.AttemptIndex == 2, "после завершения должен быть индекс последней попытки");
            Equal(2, runner2.Results.Count, "два результата");
        }

        static void AllAttemptsSaveEvents()
        {
            string path = TempCsv();
            try
            {
                SessionInfo info = SessionInfo.Create("TEST", false);
                CsvRecorder rec = new CsvRecorder(path, info, Program.SyntheticConfig());
                rec.Start();
                ExerciseRunner runner = new ExerciseRunner();
                int eventCount = 0;
                runner.AttemptFinished += r =>
                {
                    eventCount++;
                    rec.EnqueueEvent(new LogEvent("Попытка " + r.Index + ": " + (r.Success ? "успех" : "неуспех") +
                        ", ср.ошибка=" + r.MeanError.ToString("0.0", CultureInfo.InvariantCulture) + "%"));
                };
                runner.Configure(ExerciseKind.HoldPercent, 0.5, 50, 3, 0, false, true, true);
                runner.TolerancePercent = 1; // tight to get failures
                runner.Start();
                // attempt 1 - bad
                Thread.Sleep(600);
                runner.Tick(10);
                Thread.Sleep(1100);
                // attempt 2 - bad
                runner.Tick(10);
                Thread.Sleep(600);
                runner.Tick(90);
                Thread.Sleep(1100);
                // attempt 3 - bad
                runner.Tick(0);
                Thread.Sleep(600);
                runner.Tick(0);

                Equal(3, runner.Results.Count, "все 3 попытки сохранены");
                Equal(3, eventCount, "для каждой попытки должно быть событие");
                Check(!runner.Results[0].Success, "неуспешная попытка тоже сохранена");
                // E14.4 S3: публикация требует ≥1 валидного SAMPLE рядом с EVENT.
                rec.EnqueueFrame(Parse(Sample('B', 1, 100, 5, 0, true, 0)));
                Check(rec.Finish(5000), "запись завершена");
                SessionData data = CsvPlayback.Load(path);
                Check(data.Events.Count >= 3, "в CSV должны быть EVENT для всех попыток");
            }
            finally { TryDelete(path); }
        }

        static void PlotAutoFitOnLiveData()
        {
            // Regression DIAG-E5-01: live data must become visible without manual Fit.
            ChannelSeries series = new ChannelSeries(PedalChannel.Brake);
            SignalPlot plot = new SignalPlot();
            plot.Series = series;
            Check(!plot.HasView, "initially no view");
            Check(plot.AutoFollow, "autoFollow enabled by default");

            DiagFrame frame = Parse(Sample('B', 1, 100, -500, 10, true, 0));
            frame.UnwrappedTimeMs = 100;
            series.Add(frame);

            bool fitted = plot.AutoFitIfNeeded();
            Check(fitted, "AutoFitIfNeeded should fit when data appears");
            Check(plot.HasView, "view should exist after data arrives");
            Check(plot.RangeText() != "нет данных", "RangeText should show data range");
        }

        static void PlotAutoFollowExtendsRange()
        {
            // Regression DIAG-E5-01: auto-follow should keep showing new live data.
            ChannelSeries series = new ChannelSeries(PedalChannel.Throttle);
            SignalPlot plot = new SignalPlot();
            plot.Series = series;

            DiagFrame f1 = Parse(Sample('T', 1, 100, 10, 1, true, 0));
            f1.UnwrappedTimeMs = 100;
            series.Add(f1);
            plot.AutoFitIfNeeded();
            string r1 = plot.RangeText();

            DiagFrame f2 = Parse(Sample('T', 2, 5000, 20, 2, true, 0));
            f2.UnwrappedTimeMs = 5000;
            series.Add(f2);
            bool fitted = plot.AutoFitIfNeeded();
            Check(fitted, "autoFollow should extend range to new data");
            string r2 = plot.RangeText();
            Check(r1 != r2, "range should change when new data arrives in autoFollow mode");
            Check(r2.Contains("4.9"), "range should include latest timestamp in seconds");
        }

        static void PlotFitRestoresAutoFollow()
        {
            // Regression DIAG-E5-01: Fit should re-enable auto-follow after manual interaction.
            ChannelSeries series = new ChannelSeries(PedalChannel.Brake);
            SignalPlot plot = new SignalPlot();
            plot.Series = series;
            DiagFrame f1 = Parse(Sample('B', 1, 100, 1, 0, true, 0));
            f1.UnwrappedTimeMs = 100;
            series.Add(f1);
            plot.Fit();
            Check(plot.AutoFollow, "Fit should enable autoFollow");
            Check(plot.HasView, "Fit should create view");

            // Simulate no data visible after clear+old view: Fit on empty should reset cleanly.
            series.Clear();
            plot.Fit();
            Check(plot.AutoFollow, "Fit on empty series should keep autoFollow");
            Check(!plot.HasView, "Fit on empty series should have no view");
        }

        static void CsvPlaybackShowsAllSignals()
        {
            // Regression DIAG-E5-01: playback/loaded CSV should expose all 4 signals for both channels.
            string path = TempCsv();
            try
            {
                SessionInfo info = SessionInfo.Create("TEST", true);
                CsvRecorder rec = new CsvRecorder(path, info, Program.SyntheticConfig());
                rec.Start();
                DiagFrame b = Parse(Sample('B', 1, 100, -1000, 100, true, 0));
                b.Median = -999; b.Filtered = -998; b.UnwrappedTimeMs = 100; b.HostTicks = 1; b.HostUtc = DateTime.UtcNow;
                DiagFrame t = Parse(Sample('T', 1, 100, 2000, 200, true, 0));
                t.Median = 2001; t.Filtered = 2002; t.UnwrappedTimeMs = 100; t.HostTicks = 2; t.HostUtc = DateTime.UtcNow;
                rec.EnqueueFrame(b);
                rec.EnqueueFrame(t);
                Check(rec.Finish(5000), "recording should finish");

                SessionData data = CsvPlayback.Load(path);
                Check(data.Frames.Count == 2, "two frames loaded");

                ChannelSeries bs = new ChannelSeries(PedalChannel.Brake);
                ChannelSeries ts = new ChannelSeries(PedalChannel.Throttle);
                bs.AddLoaded(data.Frames);
                ts.AddLoaded(data.Frames);
                Equal(1, bs.Count, "brake sample count");
                Equal(1, ts.Count, "throttle sample count");

                SamplePoint[] bp = bs.Snapshot();
                SamplePoint[] tp = ts.Snapshot();
                Equal(-1000, bp[0].Raw, "brake RAW preserved");
                Equal(-999, bp[0].Median, "brake Median preserved");
                Equal(-998, bp[0].Filtered, "brake Filtered preserved");
                Equal(100, (long)bp[0].Hid, "brake HID preserved");
                Equal(2000, tp[0].Raw, "throttle RAW preserved");
                Equal(2001, tp[0].Median, "throttle Median preserved");
                Equal(2002, tp[0].Filtered, "throttle Filtered preserved");
                Equal(200, (long)tp[0].Hid, "throttle HID preserved");

                double minB, maxB, minT, maxT;
                Check(PlotMath.GetRangeRaw(bp, SignalLine.Raw, 0, 200, out minB, out maxB), "brake RAW range");
                Check(PlotMath.GetRangeRaw(bp, SignalLine.Median, 0, 200, out minB, out maxB), "brake Median range");
                Check(PlotMath.GetRangeRaw(bp, SignalLine.Filtered, 0, 200, out minB, out maxB), "brake Filtered range");
                Check(PlotMath.GetRangeRaw(bp, SignalLine.Hid, 0, 200, out minB, out maxB), "brake HID range");
                Check(PlotMath.GetRangeRaw(tp, SignalLine.Raw, 0, 200, out minT, out maxT), "throttle RAW range");
                Check(PlotMath.GetRangeRaw(tp, SignalLine.Median, 0, 200, out minT, out maxT), "throttle Median range");
                Check(PlotMath.GetRangeRaw(tp, SignalLine.Filtered, 0, 200, out minT, out maxT), "throttle Filtered range");
                Check(PlotMath.GetRangeRaw(tp, SignalLine.Hid, 0, 200, out minT, out maxT), "throttle HID range");
            }
            finally { TryDelete(path); }
        }

        static void FastPressReleaseCountdownTargetZero()
        {
            // Regression E8.1: FastPressRelease countdown must instruct released pedal, not 100%.
            ExerciseRunner runner = new ExerciseRunner();
            runner.Configure(ExerciseKind.FastPressRelease, 1, 100, 2, 3, false, true, true);
            Equal(0, (long)runner.PrepareTargetPercent(), "FastPressRelease prepare/countdown target should be 0%");

            runner.Start();
            Check(runner.Phase == ExercisePhase.Countdown, "should start in countdown");
            Check(Math.Abs(runner.PrepareTargetPercent() - 0.0) < 0.001, "countdown target must be 0%");
            Check(Math.Abs(runner.TargetAt(0) - 100.0) < 0.001, "running target at start of press cycle should be 100%");
        }

        static void PlotRangeTextSeconds()
        {
            // E8.1 UI: horizontal axis/range should be relative seconds, not absolute ms.
            ChannelSeries series = new ChannelSeries(PedalChannel.Brake);
            DiagFrame f1 = Parse(Sample('B', 1, 1000, 0, 0, true, 0));
            f1.UnwrappedTimeMs = 1000;
            DiagFrame f2 = Parse(Sample('B', 2, 3500, 10, 1, true, 0));
            f2.UnwrappedTimeMs = 3500;
            series.Add(f1);
            series.Add(f2);
            SignalPlot plot = new SignalPlot();
            plot.Series = series;
            plot.Fit();
            string range = plot.RangeText();
            Check(range.Contains("с"), "RangeText should use seconds: " + range);
            Check(range.Contains("0.0"), "RangeText should start at 0.0s: " + range);
            Check(range.Contains("2.5"), "RangeText should show relative end in seconds: " + range);
        }

        static void PlotPercentModeTransform()
        {
            // E8.1 UI: percent mode normalizes RAW/Median/Filtered by calibration; HID is 0..100%.
            ChannelSeries series = new ChannelSeries(PedalChannel.Brake);
            SignalPlot plot = new SignalPlot();
            plot.Series = series;
            plot.PercentMode = true;
            DiagnosticsConfig cfg = Program.SyntheticConfig();
            cfg.ZeroB = 100;
            cfg.SpanB = 900;
            plot.Config = cfg;

            SamplePoint p = new SamplePoint();
            p.Raw = 550; // (550-100)/900*100 = 50%
            p.Median = 325; // 25%
            p.Filtered = 1000; // 100%
            p.Hid = 512; // ~50.0489%

            Check(Math.Abs(plot.ValueFor(p, SignalLine.Raw) - 50.0) < 0.001, "RAW percent");
            Check(Math.Abs(plot.ValueFor(p, SignalLine.Median) - 25.0) < 0.001, "Median percent");
            Check(Math.Abs(plot.ValueFor(p, SignalLine.Filtered) - 100.0) < 0.001, "Filtered percent");
            Check(Math.Abs(plot.ValueFor(p, SignalLine.Hid) - (512.0 * 100.0 / 65535.0)) < 0.001, "HID percent");

            // Outside 0-100 must not be clipped in transform.
            p.Raw = -50;
            Check(plot.ValueFor(p, SignalLine.Raw) < 0.0, "RAW below 0% must not be clipped");
            p.Raw = 1200;
            Check(plot.ValueFor(p, SignalLine.Raw) > 100.0, "RAW above 100% must not be clipped");
        }

        static void PlotBucketsWithValueSelector()
        {
            // E8.1 UI: bucket min/max must respect display value selector (percent mode).
            SamplePoint[] points = new SamplePoint[3];
            for (int i = 0; i < points.Length; i++)
            {
                points[i] = new SamplePoint();
                points[i].TimeMs = (ulong)(i * 10);
                points[i].Raw = 100 + i * 100; // 100,200,300
            }
            Func<SamplePoint, SignalLine, double> sel = (pt, line) => ((double)pt.Raw - 100.0) * 0.5;
            DrawBucket[] buckets = PlotMath.BuildBuckets(points, SignalLine.Raw, 0, 20, 10, sel);
            Check(buckets.Length > 0, "buckets should exist");
            double min = double.MaxValue, max = double.MinValue;
            foreach (DrawBucket b in buckets) { if (b.Min < min) min = b.Min; if (b.Max > max) max = b.Max; }
            Check(Math.Abs(min - 0.0) < 0.001, "transformed min");
            Check(Math.Abs(max - 100.0) < 0.001, "transformed max");
        }

        static void CsvPlaybackRestoresCalibration()
        {
            // Regression E8.1: CSV playback must restore calibration from metadata, not zero it.
            string path = TempCsv();
            try
            {
                SessionInfo info = SessionInfo.Create("TEST", true);
                string cfgLine = "DATA ver=2.0.0 proto=2.0.0 zB=110075 sB=870452 dB=2 cB=4 rawB=0 axB=0 rejB=0" +
                    " zT=125426 sT=439482 dT=1 cT=4 rawT=0 axT=0 rejT=0 validB=1 validT=1" +
                    " customB=0,128,256,384,512,640,768,896,1023 customT=0,128,256,384,512,640,768,896,1023";
                DiagnosticsConfig cfg;
                string cfgErr;
                Check(DiagnosticsConfig.TryParse(cfgLine, out cfg, out cfgErr), "test config parse: " + cfgErr);
                CsvRecorder rec = new CsvRecorder(path, info, cfg);
                rec.Start();
                DiagFrame f = Parse(Sample('B', 1, 100, 200000, 100, true, 0));
                f.HostTicks = 1; f.HostUtc = DateTime.UtcNow;
                rec.EnqueueFrame(f);
                Check(rec.Finish(5000), "recording should finish");

                SessionData data = CsvPlayback.Load(path);
                DiagnosticsConfig loaded = MainForm.LoadConfigFromSessionData(data);
                Check(loaded != null, "config should be restored");
                Equal(110075, loaded.ZeroB, "ZeroB restored");
                Equal(870452, loaded.SpanB, "SpanB restored");
                Equal(125426, loaded.ZeroT, "ZeroT restored");
                Equal(439482, loaded.SpanT, "SpanT restored");
                Check(loaded.ValidB && loaded.ValidT, "valid flags restored");
                Check(loaded.SpanB > 0 && loaded.SpanT > 0, "span must not be zero");

                // Percent normalization should use restored calibration.
                SignalPlot plot = new SignalPlot();
                plot.Series = new ChannelSeries(PedalChannel.Brake);
                plot.PercentMode = true;
                plot.Config = loaded;
                SamplePoint p = new SamplePoint();
                p.Raw = 110075 + 435226; // ~50%
                double pct = plot.ValueFor(p, SignalLine.Raw);
                Check(pct > 49.0 && pct < 51.0, "percent normalization uses restored calibration, got " + pct.ToString(CultureInfo.InvariantCulture));
            }
            finally { TryDelete(path); }
        }

        static void CsvPlaybackMissingCalibrationSafe()
        {
            // Regression E8.1: missing calibration metadata must not produce bogus normalization.
            string path = TempCsv();
            try
            {
                // Create a CSV with no config_raw and no config_* metadata.
                File.WriteAllText(path,
                    "# Racing Pedals Diagnostics CSV\n" +
                    "# csv_format=1\n" +
                    "# firmware_version=2.0.0\n" +
                    "# protocol_version=2.0.0\n" +
                    "RECORD,CHANNEL,SEQ,DEVICE_T_MS,UNWRAPPED_T_MS,RAW,MEDIAN,FILTERED,HID_EST,VALID,ACC,MUSED,FUSED,DROP,MISSING_SINCE_PREV,HOST_TICKS,HOST_UTC\n" +
                    "SAMPLE,B,1,100,100,12345,12346,12347,100,1,1,1,1,0,0,1,2026-12-03 00:00:00.0000000Z\n",
                    Encoding.UTF8);

                SessionData data = CsvPlayback.Load(path);
                DiagnosticsConfig loaded = MainForm.LoadConfigFromSessionData(data);
                bool hasCal = loaded != null && (loaded.SpanB > 0 || loaded.SpanT > 0);
                Check(!hasCal, "missing metadata must not yield valid calibration span");

                SignalPlot plot = new SignalPlot();
                plot.Series = new ChannelSeries(PedalChannel.Brake);
                plot.PercentMode = true;
                plot.Config = loaded;
                SamplePoint p = new SamplePoint { Raw = 12345, Median = 12346, Filtered = 12347, Hid = 100 };
                // With no calibration span, ValueFor must not invent percent from zero span.
                double v = plot.ValueFor(p, SignalLine.Raw);
                Check(Math.Abs(v - 12345.0) < 0.001, "raw fallback when calibration missing, got " + v.ToString(CultureInfo.InvariantCulture));
                Check(Math.Abs(plot.ValueFor(p, SignalLine.Hid) - (100.0 * 100.0 / 65535.0)) < 0.001, "HID percent still available");
            }
            finally { TryDelete(path); }
        }

        // ===== E13.3 helpers =====
        static System.Reflection.BindingFlags NP
        {
            get { return System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance; }
        }

        static T F<T>(object o, string n)
        {
            return (T)o.GetType().GetField(n, NP).GetValue(o);
        }

        static void S(object o, string n, object v)
        {
            o.GetType().GetField(n, NP).SetValue(o, v);
        }

        static object Call(object o, string n, params object[] a)
        {
            return o.GetType().GetMethod(n, NP | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static).Invoke(o, a);
        }

        static void CallApply(object form, DiagnosticsConfig c, DeviceSession d, int g)
        {
            var m = form.GetType().GetMethod("ApplyLiveConfig", NP, null,
                new[] { typeof(DiagnosticsConfig), typeof(DeviceSession), typeof(int) }, null);
            m.Invoke(form, new object[] { c, d, g });
        }

        static void Wait(Func<bool> cond, int timeoutMs)
        {
            Stopwatch w = Stopwatch.StartNew();
            while (!cond() && w.ElapsedMilliseconds < timeoutMs) Thread.Sleep(10);
        }

        static string FullData(int sB = 2000, int axmax = 65535, string proto = "2.0.0",
            int cs = 1, int dB = 0, int cB = 0, int dT = 0, int cT = 0, int validB = 1, int validT = 1)
        {
            return "DATA ver=2.0.0 proto=" + proto + " zB=0 sB=" + sB + " dB=" + dB + " cB=" + cB +
                " rawB=0 axB=0 rejB=0" +
                " zT=0 sT=2000 dT=" + dT + " cT=" + cT + " rawT=0 axT=0 rejT=0 validB=" + validB + " validT=" + validT +
                " customB=0,8192,16384,24576,32768,40960,49152,57344,65535" +
                " customT=0,8192,16384,24576,32768,40960,49152,57344,65535" +
                " calapi=1 saved=1 known=3 maxknown=1 gen=3 flash=0 rev=7 cs=" + cs + " szB=0 ssB=2000 szT=0 ssT=2000 axmax=" + axmax;
        }

        static string RemoveField(string data, string key)
        {
            List<string> toks = data.Substring(5).Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries).ToList();
            toks.RemoveAll(t => t.StartsWith(key + "=", StringComparison.Ordinal));
            return "DATA " + string.Join(" ", toks);
        }

        static void WaitConfig(MainForm form, DeviceSession dev, int timeout)
        {
            Stopwatch w = Stopwatch.StartNew();
            while (w.ElapsedMilliseconds < timeout)
            {
                object cs = form.GetType().GetField("configSession", NP).GetValue(form);
                object cfg = form.GetType().GetField("config", NP).GetValue(form);
                if (cs == dev && cfg != null) return;
                Thread.Sleep(10);
            }
            throw new Exception("config not accepted in time");
        }

        sealed class FakeBeepPlayer : IBeepPlayer
        {
            public int Plays;
            public bool Throw;
            public ManualResetEventSlim Gate;
            public Action OnFirst;
            public void Play(int frequencyHz, int durationMs)
            {
                int n = Interlocked.Increment(ref Plays);
                if (n == 1 && OnFirst != null) OnFirst();
                if (Gate != null) Gate.Wait(2000);
                if (Throw) throw new InvalidOperationException("beep");
            }
        }

        sealed class FakeSaveFileDialog : ISaveFileDialog
        {
            readonly string preset;
            public string FileName { get; set; }
            public DialogResult Result = DialogResult.OK;
            public Action DuringShow;
            public FakeSaveFileDialog(string path) { preset = path; FileName = path; }
            public DialogResult ShowDialog(IWin32Window owner)
            {
                FileName = preset; // сохранить заданный тестом путь
                if (DuringShow != null) DuringShow();
                return Result;
            }
        }

        static void StrictSnapshotR5()
        {
            string good = FullData();
            DiagnosticsConfig cfg;
            string error;
            Check(DiagnosticsConfig.TryParseLive(good, out cfg, out error), "live good: " + error);
            // Невозможные суммы effective и saved.
            foreach (string bad in new[]
            {
                good.Replace(" sB=2000", " sB=8000000"),
                good.Replace("ssB=2000", "ssB=8000000"),
                good.Replace("rawB=0", "rawB"),            // токен без '='
                good + " junk",                            // токен без '='
                RemoveField(good, "rawB"),
                RemoveField(good, "cs"),
                good + " q=5",                             // q без a
                good + " a=5",                             // a без q
                good.Replace("cs=1", "cs=9"),
                good.Replace("gen=3", "gen=9").Replace("saved=1", "saved=0"), // saved=0 с gen/known
                // M5 (reaudit): saved=0 с незаводской saved-парой (szT=123).
                good.Replace("saved=1", "saved=0").Replace("known=3", "known=0")
                    .Replace("maxknown=1", "maxknown=0").Replace("gen=3", "gen=0")
                    .Replace("ssB=2000", "ssB=1500000").Replace("ssT=2000", "ssT=450000")
                    .Replace("szT=0", "szT=123"),
            })
            {
                Check(!DiagnosticsConfig.TryParseLive(bad, out cfg, out error),
                    "R5 live must reject: " + bad);
            }
            Check(DiagnosticsConfig.TryParseLive(good + " q=5 a=0", out cfg, out error),
                "R5 live q/a pair must accept: " + error);
            // DIAGSTAT: valid=1 и отсутствующие счётчики отклоняются.
            DiagFrame frame;
            Check(!DiagParser.TryParse("DIAGSTAT ch=B seq=1 t=10 valid=1 drop=0 noReady=0 perr=0 rej=0 v2i=0 maxgap=0 rev=7", out frame, out error),
                "R5 DIAGSTAT valid=1 must reject");
            Check(!DiagParser.TryParse("DIAGSTAT ch=B seq=1 t=10 valid=0 drop=0 rev=7", out frame, out error),
                "R5 DIAGSTAT without counters must reject");
            Check(!DiagParser.TryParse("DIAGSTAT ch=B seq=1 t=10 valid=0 drop=0 noReady=x perr=0 rej=0 v2i=0 maxgap=0 rev=7", out frame, out error),
                "R5 DIAGSTAT garbage counter must reject");
            DiagFrame stat = Parse("DIAGSTAT ch=B seq=1 t=10 valid=0 drop=0 noReady=2 perr=1 rej=3 v2i=4 maxgap=150 rev=7");
            Equal(2, stat.NoReady, "R5 noReady");
            Equal(1, stat.Perr, "R5 perr");
            Equal(3, stat.Rej, "R5 rej");
            Equal(4, stat.V2i, "R5 v2i");
            Equal(150, stat.Maxgap, "R5 maxgap");
            Console.WriteLine("strict snapshot R5 checks passed.");
        }

        static void LiveConfigValidatorTests()
        {
            string good = FullData();
            string reason;
            Check(LiveConfigValidator.Validate(good, out reason), "valid DATA: " + reason);
            foreach (string key in new[] { "ver", "proto", "zB", "sB", "dB", "cB", "rawB", "axB", "rejB",
                "zT", "sT", "dT", "cT", "rawT", "axT", "rejT", "validB", "validT", "customB", "customT",
                "cs", "szB", "ssB", "szT", "ssT", "axmax", "calapi", "saved", "known", "maxknown", "gen", "flash", "rev" })
            {
                Check(!LiveConfigValidator.Validate(RemoveField(good, key), out reason), "missing " + key + " must fail");
            }
            Check(!LiveConfigValidator.Validate(good + " axmax=65535", out reason), "duplicate must fail");
            Check(!LiveConfigValidator.Validate(FullData(axmax: 1023), out reason), "axmax 1023 must fail");
            Check(!LiveConfigValidator.Validate(FullData(validB: 2), out reason), "validB=2 must fail");
            string eight = good.Replace("customB=0,8192,16384,24576,32768,40960,49152,57344,65535",
                "customB=0,8192,16384,24576,32768,40960,49152,57344");
            Check(!LiveConfigValidator.Validate(eight, out reason), "8 points must fail");
            string big = good.Replace("customB=0,8192", "customB=0,65536");
            Check(!LiveConfigValidator.Validate(big, out reason), "point 65536 must fail");
            Check(!LiveConfigValidator.Validate(FullData(dB: 31), out reason), "dB=31 must fail");
            Check(!LiveConfigValidator.Validate(FullData(dT: 31), out reason), "dT=31 must fail");
            Check(!LiveConfigValidator.Validate(FullData(cB: 5), out reason), "cB=5 must fail");
            Check(!LiveConfigValidator.Validate(FullData(cT: 5), out reason), "cT=5 must fail");
            Check(!LiveConfigValidator.Validate(FullData(cs: 3), out reason), "cs=3 must fail");
            Check(LiveConfigValidator.Validate(FullData(cs: 2), out reason), "cs=2 must pass");
            Check(LiveConfigValidator.Validate(FullData(dB: 30, cB: 4, cs: 0), out reason), "boundaries must pass");
            Console.WriteLine("live config validator checks passed.");
        }

        static void RecordingGateTests()
        {
            string reason;
            Check(RecordingGate.Evaluate(DataSourceMode.Synthetic, false, false, null, false, null, out reason), "synthetic allowed");
            Check(!RecordingGate.Evaluate(DataSourceMode.Playback, true, true, null, false, null, out reason), "playback blocked");
            Check(!RecordingGate.Evaluate(DataSourceMode.None, true, true, null, false, null, out reason), "none blocked");
            DiagnosticsConfig cfg; string err;
            Check(DiagnosticsConfig.TryParse(FullData(), out cfg, out err), "parse full");
            Check(!RecordingGate.Evaluate(DataSourceMode.Live, false, false, cfg, false, FullData(), out reason), "no session");
            Check(!RecordingGate.Evaluate(DataSourceMode.Live, true, false, cfg, true, FullData(), out reason), "not connected");
            Check(!RecordingGate.Evaluate(DataSourceMode.Live, true, true, null, true, FullData(), out reason), "null config");
            Check(!RecordingGate.Evaluate(DataSourceMode.Live, true, true, cfg, false, FullData(), out reason), "stale config");
            DiagnosticsConfig badProto;
            Check(DiagnosticsConfig.TryParse(FullData(proto: "1.1"), out badProto, out err), "parse proto");
            Check(!RecordingGate.Evaluate(DataSourceMode.Live, true, true, badProto, true, FullData(proto: "1.1"), out reason), "bad proto");
            DiagnosticsConfig badAx;
            Check(DiagnosticsConfig.TryParse(FullData(axmax: 1023), out badAx, out err), "parse ax");
            Check(!RecordingGate.Evaluate(DataSourceMode.Live, true, true, badAx, true, FullData(axmax: 1023), out reason), "bad axmax");
            Check(RecordingGate.Evaluate(DataSourceMode.Live, true, true, cfg, true, FullData(), out reason), "valid live");
            Console.WriteLine("recording gate checks passed.");
        }

        static void CountdownSignalTests()
        {
            CountdownSignal s = new CountdownSignal();
            int sec;
            BeepKind k = s.Update(ExercisePhase.Countdown, 1, 3.0, out sec);
            Check(k == BeepKind.Tick && sec == 3, "tick 3");
            k = s.Update(ExercisePhase.Countdown, 1, 2.99, out sec);
            Check(k == BeepKind.None, "no repeat same second");
            k = s.Update(ExercisePhase.Countdown, 1, 2.0, out sec);
            Check(k == BeepKind.Tick && sec == 2, "tick 2");
            k = s.Update(ExercisePhase.Running, 1, 0, out sec);
            Check(k == BeepKind.Go, "go");
            k = s.Update(ExercisePhase.Running, 1, 0, out sec);
            Check(k == BeepKind.None, "no repeat go");
            k = s.Update(ExercisePhase.Idle, 1, 0, out sec);
            Check(k == BeepKind.None, "idle");
            k = s.Update(ExercisePhase.Countdown, 1, 3.0, out sec);
            Check(k == BeepKind.Tick && sec == 3, "restart countdown");
            k = s.Update(ExercisePhase.Countdown, 1, 3.0, out sec);
            Check(k == BeepKind.None, "same attempt same sec none");
            k = s.Update(ExercisePhase.Countdown, 2, 3.0, out sec);
            Check(k == BeepKind.Tick && sec == 3, "new attempt ticks");
            BeepToken t = new BeepToken(); t.Epoch = 5; t.Attempt = 2; t.Second = 3;
            Check(CountdownSignal.IsCurrent(t, 5, ExercisePhase.Countdown, 2, 3), "current tick");
            Check(!CountdownSignal.IsCurrent(t, 6, ExercisePhase.Countdown, 2, 3), "wrong epoch");
            Check(!CountdownSignal.IsCurrent(t, 5, ExercisePhase.Running, 2, 3), "wrong phase");
            Check(!CountdownSignal.IsCurrent(t, 5, ExercisePhase.Countdown, 2, 2), "wrong second");
            Check(!CountdownSignal.IsCurrent(t, 5, ExercisePhase.Countdown, 1, 3), "wrong attempt");
            BeepToken g = new BeepToken(); g.Epoch = 5; g.Attempt = 2; g.Go = true;
            Check(CountdownSignal.IsCurrent(g, 5, ExercisePhase.Running, 2, 0), "current go");
            Check(!CountdownSignal.IsCurrent(g, 5, ExercisePhase.Countdown, 2, 0), "go wrong phase");
            Console.WriteLine("countdown signal checks passed.");
        }

        static void BeepPlayerTests()
        {
            using (MainForm form = new MainForm())
            {
                FakeBeepPlayer p = new FakeBeepPlayer();
                S(form, "beepPlayer", p);
                S(form, "currentBeepPhase", (int)ExercisePhase.Running);
                S(form, "currentBeepAttempt", 1);
                S(form, "currentBeepSecond", 0);
                S(form, "beepEpoch", 7);
                p.OnFirst = () => S(form, "beepEpoch", 8); // отмена после первого Play
                BeepToken go = new BeepToken(); go.Epoch = 7; go.Attempt = 1; go.Go = true;
                Call(form, "EnqueueBeep", go);
                Wait(() => p.Plays >= 1, 2000);
                Thread.Sleep(300);
                Check(p.Plays == 1, "cancel between two Play suppresses second, got " + p.Plays);

                FakeBeepPlayer p2 = new FakeBeepPlayer();
                p2.Gate = new ManualResetEventSlim(false);
                S(form, "beepPlayer", p2);
                S(form, "beepEpoch", 20);
                S(form, "currentBeepPhase", (int)ExercisePhase.Countdown);
                S(form, "currentBeepAttempt", 1);
                S(form, "currentBeepSecond", 3);
                BeepToken tick = new BeepToken(); tick.Epoch = 20; tick.Attempt = 1; tick.Second = 3;
                Call(form, "EnqueueBeep", tick);
                Wait(() => p2.Plays == 1, 2000);
                S(form, "currentBeepPhase", (int)ExercisePhase.Running);
                S(form, "currentBeepSecond", 0);
                BeepToken go2 = new BeepToken(); go2.Epoch = 20; go2.Attempt = 1; go2.Go = true;
                Call(form, "EnqueueBeep", go2);
                p2.Gate.Set();
                Wait(() => p2.Plays >= 2, 2000);
                Check(p2.Plays == 2, "Go not lost while busy, got " + p2.Plays);

                FakeBeepPlayer p3 = new FakeBeepPlayer(); p3.Throw = true;
                S(form, "beepPlayer", p3);
                S(form, "beepEpoch", 30);
                S(form, "currentBeepPhase", (int)ExercisePhase.Countdown);
                S(form, "currentBeepAttempt", 1);
                S(form, "currentBeepSecond", 2);
                BeepToken t3 = new BeepToken(); t3.Epoch = 30; t3.Attempt = 1; t3.Second = 2;
                Call(form, "EnqueueBeep", t3);
                Wait(() => p3.Plays == 1, 2000);
                Wait(() => F<int>(form, "beepBusy") == 0, 2000);
                Check(F<int>(form, "beepBusy") == 0, "busy released after throw");
                p3.Throw = false;
                S(form, "currentBeepSecond", 1);
                BeepToken t4 = new BeepToken(); t4.Epoch = 30; t4.Attempt = 1; t4.Second = 1;
                Call(form, "EnqueueBeep", t4);
                Wait(() => p3.Plays == 2, 2000);
                Check(p3.Plays == 2, "subsequent signal plays after throw");
            }
            Console.WriteLine("beep player checks passed.");
        }

        static void RecordingUiStateTests()
        {
            using (MainForm form = new MainForm())
            {
                Button btn = F<Button>(form, "recordToggleBtn");
                Panel rec = F<Panel>(form, "recIndicator");
                Rectangle bounds0 = rec.Bounds;
                Call(form, "SyncRecordingUi");
                Check(btn.Text == "Начать запись" && !btn.Enabled, "initial disabled");
                string path = TempCsv();
                try
                {
                    CsvRecorder r = new CsvRecorder(path, SessionInfo.Create("TEST", true), Program.SyntheticConfig());
                    r.Start();
                    S(form, "recorder", r);
                    Call(form, "SyncRecordingUi");
                    Check(btn.Text == "Остановить запись" && btn.Enabled, "active");
                    Check(rec.Bounds == bounds0, "REC bounds stable active");
                    S(form, "recVisible", true);
                    Call(form, "SyncRecordingUi");
                    Check(rec.Bounds == bounds0, "REC bounds stable visible");
                    Check(r.Finish(5000), "finish");
                    Call(form, "SyncRecordingUi");
                    Check(btn.Text == "Начать запись", "completed resets");
                    Check(rec.Bounds == bounds0, "REC bounds stable completed");

                    // IsFinishing
                    string path2 = TempCsv();
                    try
                    {
                        CsvRecorder r2 = new CsvRecorder(path2, SessionInfo.Create("TEST", true), Program.SyntheticConfig());
                        r2.WriteDelayMs = 100;
                        r2.Start();
                        for (int i = 0; i < 5; i++)
                        {
                            DiagFrame f = Parse(Sample('B', (uint)(i + 1), (uint)(100 + i), i, 0, true, 0));
                            f.HostTicks = i + 1; f.HostUtc = DateTime.UtcNow;
                            r2.EnqueueFrame(f);
                        }
                        bool ok = r2.Finish(0);
                        Check(!ok && r2.IsFinishing, "is finishing");
                        S(form, "recorder", r2);
                        Call(form, "SyncRecordingUi");
                        Check(btn.Text == "Завершение…" && !btn.Enabled, "finishing state");
                        Check(rec.Bounds == bounds0, "REC bounds stable finishing");
                        Check(r2.WaitForFinish(5000), "finish eventually");
                        S(form, "recorder", null);
                    }
                    finally { TryDelete(path2); }
                }
                finally { TryDelete(path); }
            }
            Console.WriteLine("recording ui checks passed.");
        }

        static void DataSourceModeTests()
        {
            using (MainForm form = new MainForm())
            {
                Check((DataSourceMode)Call(form, "CurrentSourceMode") == DataSourceMode.None, "none");
                S(form, "playbackData", new SessionData());
                Check((DataSourceMode)Call(form, "CurrentSourceMode") == DataSourceMode.Playback, "playback");
                S(form, "playbackData", null);
                DeviceSession dev = new DeviceSession(name => new MemoryTransport(name));
                S(form, "session", dev);
                Check((DataSourceMode)Call(form, "CurrentSourceMode") == DataSourceMode.None, "disconnected none");
                S(form, "syntheticMode", true);
                S(form, "syntheticReader", new TelemetryReader(new MemoryTransport("S"),
                    new[] { new ChannelStats(PedalChannel.Brake), new ChannelStats(PedalChannel.Throttle) }));
                Check((DataSourceMode)Call(form, "CurrentSourceMode") == DataSourceMode.Synthetic, "synthetic");
                dev.Stop();
            }
            Console.WriteLine("data source mode checks passed.");
        }

        static void SessionGenerationTests()
        {
            List<MemoryTransport> created = new List<MemoryTransport>();
            Func<string, ITransport> factory = name => { MemoryTransport t = new MemoryTransport(name); created.Add(t); return t; };
            using (MainForm form = new MainForm())
            {
                DeviceSession dev = new DeviceSession(factory);
                S(form, "session", dev);
                Call(form, "WireSession", dev);
                dev.Connect("MEM");
                created[0].Feed(FullData() + "\n");
                WaitConfig(form, dev, 2000);
                DiagnosticsConfig c1 = F<DiagnosticsConfig>(form, "config");
                int rev1 = F<int>(form, "configRevision");
                int gen1 = dev.CurrentGeneration;
                Check(gen1 >= 1, "gen1");
                CallApply(form, Program.SyntheticConfig(), dev, gen1 - 1);
                Check(F<int>(form, "configRevision") == rev1, "stale gen ignored");
                Check(ReferenceEquals(F<DiagnosticsConfig>(form, "config"), c1), "config unchanged stale");
                DiagnosticsConfig c2; string e2;
                Check(DiagnosticsConfig.TryParse(FullData(sB: 3000), out c2, out e2), "parse c2");
                CallApply(form, c2, dev, gen1);
                Check(F<int>(form, "configRevision") == rev1 + 1, "same gen accepted");
                dev.Stop();
                int rev2 = F<int>(form, "configRevision");
                CallApply(form, c2, dev, gen1);
                Check(F<int>(form, "configRevision") == rev2, "stopped session ignored");
            }
            Console.WriteLine("session generation checks passed.");
        }

        static void StartRecordingFlowTests()
        {
            List<MemoryTransport> created = new List<MemoryTransport>();
            Func<string, ITransport> factory = name => { MemoryTransport t = new MemoryTransport(name); created.Add(t); return t; };
            using (MainForm form = new MainForm())
            {
                DeviceSession dev = new DeviceSession(factory);
                S(form, "session", dev);
                Call(form, "WireSession", dev);
                dev.Connect("MEM");
                created[0].Feed(FullData() + "\n");
                WaitConfig(form, dev, 2000);
                // E14.4 S2: старт записи требует свежее измерение текущего поколения/rev.
                created[0].Feed(Sample('B', 1, 100, 5, 0, true, 0) + "\n");
                for (int i = 0; i < 400 && F<long>(form, "lastSampleHostTicks") == 0; i++) { Application.DoEvents(); Thread.Sleep(5); }
                Check(F<long>(form, "lastSampleHostTicks") != 0, "fresh sample before recording");
                Check(F<Button>(form, "recordToggleBtn").Enabled, "button enabled after config accepted");
                string path = TempCsv();
                try
                {
                    FakeSaveFileDialog dlg = new FakeSaveFileDialog(path);
                    S(form, "saveFileDialogFactory", (Func<ISaveFileDialog>)(() => dlg));
                    Call(form, "StartRecording");
                    CsvRecorder rec = F<CsvRecorder>(form, "recorder");
                    Check(rec != null && rec.IsActive, "recording started");
                    // E14.4 S3: во время записи существует только .partial.
                    Check(File.Exists(path + ".partial"), "partial file created during recording");
                    Check(!File.Exists(path), "target not published during recording");
                    created[0].Feed(Sample('B', 2, 110, 6, 0, true, 0) + "\n");
                    for (int i = 0; i < 400 && rec.WrittenFrames < 1; i++) { Application.DoEvents(); Thread.Sleep(5); }
                    Call(form, "StopRecording");
                    Check(rec.IsCompleted, "completed");
                    // Публикация: минимум один валидный SAMPLE записан без ошибок.
                    Check(rec.IsPublished, "published after clean stop");
                    Check(File.Exists(path), "target published after stop");
                    Check(!File.Exists(path + ".partial"), "partial moved after stop");
                }
                finally { TryDelete(path); TryDelete(path + ".partial"); }

                string path2 = TempCsv();
                try
                {
                    File.WriteAllText(path2, "KEEP");
                    FakeSaveFileDialog dlg2 = new FakeSaveFileDialog(path2);
                    dlg2.DuringShow = () => dev.Stop();
                    S(form, "saveFileDialogFactory", (Func<ISaveFileDialog>)(() => dlg2));
                    Call(form, "StartRecording");
                    Check(F<CsvRecorder>(form, "recorder") == null, "abort disconnect no recorder");
                    Check(File.ReadAllText(path2) == "KEEP", "existing file preserved disconnect");
                }
                finally { TryDelete(path2); }

                dev = new DeviceSession(factory);
                S(form, "session", dev);
                Call(form, "WireSession", dev);
                dev.Connect("MEM");
                created[created.Count - 1].Feed(FullData() + "\n");
                WaitConfig(form, dev, 2000);
                long sampleTicksBefore3 = F<long>(form, "lastSampleHostTicks");
                created[created.Count - 1].Feed(Sample('B', 1, 100, 5, 0, true, 0) + "\n");
                for (int i = 0; i < 400 && F<long>(form, "lastSampleHostTicks") == sampleTicksBefore3; i++) { Application.DoEvents(); Thread.Sleep(5); }
                string path3 = TempCsv();
                try
                {
                    File.WriteAllText(path3, "KEEP");
                    DiagnosticsConfig cnew; string e;
                    DiagnosticsConfig.TryParse(FullData(sB: 9000), out cnew, out e);
                    FakeSaveFileDialog dlg3 = new FakeSaveFileDialog(path3);
                    dlg3.DuringShow = () => CallApply(form, cnew, dev, dev.CurrentGeneration);
                    S(form, "saveFileDialogFactory", (Func<ISaveFileDialog>)(() => dlg3));
                    Call(form, "StartRecording");
                    Check(F<CsvRecorder>(form, "recorder") == null, "abort config change no recorder");
                    Check(File.ReadAllText(path3) == "KEEP", "existing file preserved config change");
                }
                finally { TryDelete(path3); }
                dev.Stop();
            }
            Console.WriteLine("start recording flow checks passed.");
        }

        static void ExistingFilePreservedTests()
        {
            using (MainForm form = new MainForm())
            {
                string path = TempCsv();
                try
                {
                    File.WriteAllText(path, "KEEP");
                    FakeSaveFileDialog dlg = new FakeSaveFileDialog(path);
                    S(form, "saveFileDialogFactory", (Func<ISaveFileDialog>)(() => dlg));
                    Call(form, "StartRecording");
                    Check(F<CsvRecorder>(form, "recorder") == null, "no recorder pre-dialog gate");
                    Check(File.ReadAllText(path) == "KEEP", "file preserved pre-dialog gate");
                }
                finally { TryDelete(path); }
            }
            Console.WriteLine("existing file preserved checks passed.");
        }

        static void StaleCallbackTests()
        {
            List<MemoryTransport> created = new List<MemoryTransport>();
            Func<string, ITransport> factory = name => { MemoryTransport t = new MemoryTransport(name); created.Add(t); return t; };
            using (MainForm form = new MainForm())
            {
                DeviceSession dev = new DeviceSession(factory);
                S(form, "session", dev);
                Call(form, "WireSession", dev);
                dev.Connect("MEM");
                created[0].Feed(FullData() + "\n");
                WaitConfig(form, dev, 2000);
                int gen = dev.CurrentGeneration;
                int rev = F<int>(form, "configRevision");
                DiagnosticsConfig stale; string e;
                DiagnosticsConfig.TryParse(FullData(sB: 5000), out stale, out e);
                CallApply(form, stale, dev, gen - 1);
                Check(F<int>(form, "configRevision") == rev, "stale generation ignored");
                DeviceSession other = new DeviceSession(factory);
                CallApply(form, stale, other, gen);
                Check(F<int>(form, "configRevision") == rev, "stale session ignored");
                dev.Stop();
                other.Stop();
            }
            Console.WriteLine("stale callback checks passed.");
        }

        static void CsvDeterministicMetadata()
        {
            // E13.3 (M-05, req.5): сравнение CSV на идентичных данных —
            // SAMPLE/VALIDITY_LOSS + содержательные метаданные конфигурации;
            // исключаются только временные/сессионные поля. Отдельно проверяется
            // отсутствие ошибок записи и необоснованных потерь.
            string p1 = TempCsv();
            string p2 = TempCsv();
            try
            {
                DiagnosticsConfig cfg;
                string cfgErr;
                Check(DiagnosticsConfig.TryParse(FullData(), out cfg, out cfgErr), "cfg parse: " + cfgErr);
                List<DiagFrame> frames = new List<DiagFrame>();
                for (int i = 0; i < 50; i++)
                {
                    DiagFrame b = Parse(Sample('B', (uint)(i + 1), (uint)(1000 + i * 10), 1000 + i, (uint)(i * 100), true, 0));
                    b.Median = 1000 + i; b.Filtered = 1000 + i; b.UnwrappedTimeMs = 1000 + (ulong)i * 10;
                    b.HostTicks = i + 1; b.HostUtc = new DateTime(2026, 12, 6, 12, 0, 0, DateTimeKind.Utc);
                    frames.Add(b);
                    DiagFrame t = Parse(Sample('T', (uint)(i + 1), (uint)(1000 + i * 10), 2000 + i, (uint)(i * 200), true, 0));
                    t.Median = 2000 + i; t.Filtered = 2000 + i; t.UnwrappedTimeMs = 1000 + (ulong)i * 10;
                    t.HostTicks = i + 1; t.HostUtc = new DateTime(2026, 12, 6, 12, 0, 0, DateTimeKind.Utc);
                    frames.Add(t);
                }
                Action<string> write = path =>
                {
                    CsvRecorder r = new CsvRecorder(path, SessionInfo.Create("DET", true), cfg);
                    r.Start();
                    foreach (DiagFrame f in frames) r.EnqueueFrame(f);
                    Check(r.Finish(5000), "finish: " + r.LastError);
                };
                write(p1);
                write(p2);

                SessionData d1 = CsvPlayback.Load(p1);
                SessionData d2 = CsvPlayback.Load(p2);
                Equal(d1.Frames.Count, d2.Frames.Count, "frame count equal");
                Equal(frames.Count, d1.Frames.Count, "all frames written");
                for (int i = 0; i < d1.Frames.Count; i++)
                {
                    DiagFrame a = d1.Frames[i], b = d2.Frames[i];
                    Equal(a.Channel == b.Channel ? 1 : 0, 1, "channel equal");
                    Equal(a.Seq, b.Seq, "seq equal");
                    Equal(a.Raw, b.Raw, "raw equal");
                    Equal(a.Median, b.Median, "median equal");
                    Equal(a.Filtered, b.Filtered, "filtered equal");
                    Equal((long)a.Hid, (long)b.Hid, "hid equal");
                    Check(a.Valid == b.Valid, "valid equal");
                }
                // содержательные метаданные конфигурации
                foreach (string key in new[] { "config_raw", "config_zB", "config_sB", "config_dB", "config_cB",
                    "config_zT", "config_sT", "config_dT", "config_cT", "config_pointsB", "config_pointsT",
                    "firmware_version", "protocol_version", "csv_format", "tool_version" })
                {
                    Equal(d1.Get(key).Length, d2.Get(key).Length, "meta len " + key);
                    Check(string.Equals(d1.Get(key), d2.Get(key), StringComparison.Ordinal), "meta equal " + key);
                }
                // нет ошибок записи и необоснованных потерь
                foreach (SessionData d in new[] { d1, d2 })
                {
                    Check(string.IsNullOrEmpty(d.Get("write_error")), "no write_error");
                    Equal(0, int.Parse(d.Get("dropped_queue_items") ?? "0", CultureInfo.InvariantCulture), "no dropped items");
                }
            }
            finally { TryDelete(p1); TryDelete(p2); }
            Console.WriteLine("csv deterministic metadata checks passed.");
        }

        static void ResultsListTests()
        {
            // E13.3 (rev.2): список результатов — последняя попытка сверху,
            // обновление только при изменении, без перерисовки на каждом тике.
            using (MainForm form = new MainForm())
            {
                ListBox box = F<ListBox>(form, "resultsBox");
                ExerciseRunner ex = F<ExerciseRunner>(form, "exercise");
                var results = (List<ExerciseAttemptResult>)ex.Results;
                results.Clear();
                for (int i = 1; i <= 3; i++)
                    results.Add(new ExerciseAttemptResult { Index = i, Success = i % 2 == 0, Practice = false, MeanError = i });
                Call(form, "UpdateExerciseUi");
                Check(box.Items.Count == 3, "3 results shown");
                Check(box.Items[0].ToString().Contains("Попытка 3"), "last attempt first, got: " + box.Items[0]);
                Check(box.Items[2].ToString().Contains("Попытка 1"), "first attempt last");
                string first = box.Items[0].ToString();
                // повторный вызов без изменений — список не перестраивается
                Call(form, "UpdateExerciseUi");
                Check(box.Items.Count == 3 && first == box.Items[0].ToString(), "no rebuild without change");
                // добавление результата обновляет и сохраняет порядок
                results.Add(new ExerciseAttemptResult { Index = 4, Success = true, Practice = false, MeanError = 5 });
                Call(form, "UpdateExerciseUi");
                Check(box.Items.Count == 4 && box.Items[0].ToString().Contains("Попытка 4"), "new result on top");
                Check(box.MinimumSize.Height >= 90, "results area sized for >=5 rows");
            }
            Console.WriteLine("results list checks passed.");
        }

        static void CountdownDefaultAndBlockReasonTests()
        {
            using (MainForm form = new MainForm())
            {
                NumericUpDown cd = F<NumericUpDown>(form, "countdownUp");
                Check((int)cd.Value == 3, "default countdown is 3, got " + cd.Value);
                Button btn = F<Button>(form, "recordToggleBtn");
                Label status = F<Label>(form, "recordStatusLbl");
                Call(form, "SyncRecordingUi");
                Check(!btn.Enabled, "button disabled without session");
                Check(!string.IsNullOrEmpty(status.Text), "block reason shown: " + status.Text);
            }
            Console.WriteLine("countdown/block reason checks passed.");
        }

        static void BeepPlayerSmokeTests()
        {
            // E13.3 rev.3: собственный тональный исполнитель не должен бросать исключение.
            ToneBeepPlayer player = new ToneBeepPlayer();
            player.Play(800, 100);
            player.Play(1200, 100);
            Console.WriteLine("beep player smoke checks passed.");
        }

        static void PlaybackToLiveTests()
        {
            // E13.3 rev.3: после воспроизведения и повторного подключения — переход в Live.
            List<MemoryTransport> created = new List<MemoryTransport>();
            Func<string, ITransport> factory = name => { MemoryTransport t = new MemoryTransport(name); created.Add(t); return t; };
            using (MainForm form = new MainForm())
            {
                DeviceSession dev = new DeviceSession(factory);
                S(form, "session", dev);
                Call(form, "WireSession", dev);
                dev.Connect("MEM");
                created[0].Feed(FullData() + "\n");
                WaitConfig(form, dev, 2000);

                SessionData data = new SessionData();
                for (int i = 0; i < 5; i++)
                {
                    DiagFrame f = new DiagFrame();
                    f.Channel = PedalChannel.Brake; f.Kind = FrameKind.Sample; f.UnwrappedTimeMs = (ulong)i * 1000;
                    data.Frames.Add(f);
                }
                S(form, "playbackData", data);
                S(form, "playbackActive", true);
                S(form, "playbackIndex", 3);
                var timer = F<System.Windows.Forms.Timer>(form, "playbackTimer");
                timer.Start();
                Check((DataSourceMode)Call(form, "CurrentSourceMode") == DataSourceMode.Playback, "playback mode");

                Call(form, "EnterLiveMode");
                Check(F<SessionData>(form, "playbackData") == null, "playback cleared");
                Check(!(bool)F<bool>(form, "playbackActive"), "playback stopped");
                Check(!timer.Enabled, "playback timer stopped");
                Label lbl = F<Label>(form, "recordTimerLbl");
                Check(lbl.Text == "00:00.0", "timer reset, got " + lbl.Text);
                Check((DataSourceMode)Call(form, "CurrentSourceMode") == DataSourceMode.Live, "live mode");
                dev.Stop();
            }
            Console.WriteLine("playback to live checks passed.");
        }

        static void PlaybackTimerTests()
        {
            // E13.3 rev.3: таймер воспроизведения по фактической позиции CSV.
            using (MainForm form = new MainForm())
            {
                SessionData data = new SessionData();
                for (int i = 0; i < 5; i++)
                {
                    DiagFrame f = new DiagFrame();
                    f.Channel = PedalChannel.Brake; f.Kind = FrameKind.Sample; f.UnwrappedTimeMs = (ulong)i * 1000;
                    f.HostTicks = i + 1; f.HostUtc = DateTime.UtcNow;
                    data.Frames.Add(f);
                }
                S(form, "playbackData", data);
                S(form, "playbackIndex", 3);
                long pos = (long)Call(form, "PlaybackPositionMs");
                Check(pos == 2000, "position at index 3 = 2000ms, got " + pos);
                string clock = (string)Call(form, "FormatClock", pos);
                Check(clock == "00:02.0", "format 2s, got " + clock);
                S(form, "playbackIndex", data.Frames.Count);
                S(form, "playbackActive", false);
                Label lbl = F<Label>(form, "recordTimerLbl");
                lbl.Text = "00:05.0";
                Call(form, "TogglePlayback"); // повтор с начала — сброс таймера
                Check(lbl.Text == "00:00.0", "timer reset on replay from start, got " + lbl.Text);
                S(form, "playbackActive", false);
                F<System.Windows.Forms.Timer>(form, "playbackTimer").Stop();
            }
            Console.WriteLine("playback timer checks passed.");
        }

        // ===== E14.4 (DIA-01..06, DIA-08-lite) =====

        static void E14Dia01GateInvalidationAndSpan()
        {
            string reason;
            Check(!LiveConfigValidator.Validate(FullData(sB: 0), out reason), "span=0 blocked by validator");
            Check(LiveConfigValidator.Validate(FullData(), out reason), "valid DATA passes validator: " + reason);
            using (MainForm form = new MainForm())
            {
                MemoryTransport transport = new MemoryTransport("E14-DIA1");
                DeviceSession dev = new DeviceSession(name => transport);
                S(form, "session", dev);
                Call(form, "WireSession", dev);
                try
                {
                    dev.Connect("E14-DIA1");
                    transport.Feed(FullData() + "\n");
                    WaitConfig(form, dev, 2000);
                    Check((bool)Call(form, "ConfigFromCurrentSession"), "gate open after valid DATA");
                    transport.Feed(Sample('B', 1, 100, 5, 0, true, 0) + "\n");
                    Wait(() => F<long>(form, "lastSampleHostTicks") != 0, 2000);
                    transport.Feed("ERR status\n");
                    Wait(() => !(bool)Call(form, "ConfigFromCurrentSession"), 2000);
                    Check(!(bool)Call(form, "ConfigFromCurrentSession"), "gate blocked after ERR GET (DIA-01)");
                    transport.Feed(FullData() + "\n");
                    Wait(() => (bool)Call(form, "ConfigFromCurrentSession"), 2000);
                }
                finally { dev.Stop(); }
            }
        }

        static void E14Dia02SingleDiagOnAndRevBoundary()
        {
            MemoryTransport t = new MemoryTransport("E14-DIA2");
            ChannelStats[] st = { new ChannelStats(PedalChannel.Brake), new ChannelStats(PedalChannel.Throttle) };
            TelemetryReader reader = new TelemetryReader(t, st);
            reader.Start();
            try
            {
                t.Feed(FullData() + "\n");
                Wait(() => t.SentLines.Contains("DIAG ON"), 2000);
                t.Feed("OK\n");
                Wait(() => reader.DiagEnabled, 2000);
                t.Feed(FullData() + "\n");
                Thread.Sleep(200);
                int count = 0;
                foreach (string s in t.SentLines) if (s == "DIAG ON") count++;
                Equal(1, count, "single DIAG ON per enable");
            }
            finally { reader.Stop(); t.Dispose(); }

            string path = TempCsv();
            try
            {
                using (MainForm form = new MainForm())
                {
                    MemoryTransport transport = new MemoryTransport("E14-DIA2B");
                    DeviceSession dev = new DeviceSession(name => transport);
                    S(form, "session", dev);
                    Call(form, "WireSession", dev);
                    dev.Connect("E14-DIA2B");
                    transport.Feed(FullData() + "\n");
                    WaitConfig(form, dev, 2000);
                    DiagnosticsConfig cfg = F<DiagnosticsConfig>(form, "config");
                    CsvRecorder rec = new CsvRecorder(path, SessionInfo.Create("E14-DIA2B", false, dev.CurrentGeneration), cfg);
                    rec.Generation = dev.CurrentGeneration;
                    rec.Start();
                    S(form, "recorder", rec);
                    transport.Feed(Sample('B', 1, 100, 111, 0, true, 0) + "\n");
                    Wait(() => rec.WrittenFrames >= 1, 2000);
                    DiagFrame late = Parse(Sample('B', 2, 110, 999, 0, true, 0));
                    var m = form.GetType().GetMethod("OnFrameReceived", NP, null, new[] { typeof(int), typeof(DiagFrame) }, null);
                    m.Invoke(form, new object[] { dev.CurrentGeneration - 1, late });
                    Thread.Sleep(100);
                    Application.DoEvents();
                    Equal(1, rec.WrittenFrames, "late old-gen frame not recorded");
                    string rev8 = Sample('B', 3, 120, 222, 0, true, 0).Replace("rev=7", "rev=8");
                    transport.Feed(rev8 + "\n");
                    Stopwatch w = Stopwatch.StartNew();
                    while (w.ElapsedMilliseconds < 3000 && rec.IsActive) { Application.DoEvents(); Thread.Sleep(10); }
                    Check(!rec.IsActive, "recording stopped on rev change");
                    Check(rec.IsPublished, "rev-boundary file published");
                    SessionData data = CsvPlayback.Load(path);
                    Equal(1, data.Frames.Count, "only rev7 frame in file");
                    Equal(111, data.Frames[0].Raw, "first frame preserved");
                    S(form, "recorder", null);
                    dev.Stop();
                }
            }
            finally { TryDelete(path); TryDelete(path + ".partial"); }
        }

        static void E14Dia02OpenCsvStopsSynthetic()
        {
            using (MainForm form = new MainForm(true))
            {
                Check(F<TelemetryReader>(form, "syntheticReader") != null, "synthetic running before");
                SessionData data = new SessionData();
                DiagFrame b = new DiagFrame();
                b.Channel = PedalChannel.Brake; b.Kind = FrameKind.Sample; b.Seq = 1; b.UnwrappedTimeMs = 0; b.Raw = 10; b.Valid = true; b.HostUtc = DateTime.UtcNow;
                data.Frames.Add(b);
                DiagFrame th = new DiagFrame();
                th.Channel = PedalChannel.Throttle; th.Kind = FrameKind.Sample; th.Seq = 1; th.UnwrappedTimeMs = 10; th.Raw = 20; th.Valid = true; th.HostUtc = DateTime.UtcNow;
                data.Frames.Add(th);
                Call(form, "TransitionToPlayback", data, "virtual.csv");
                Check(F<TelemetryReader>(form, "syntheticReader") == null, "synthetic stopped on playback transition");
                Check(!(bool)F<bool>(form, "syntheticMode"), "synthetic mode off");
                Check(Call(form, "CurrentSourceMode").ToString() == "Playback", "source is Playback");
                ChannelSeries[] series = F<ChannelSeries[]>(form, "series");
                int cb = series[0].Snapshot().Length;
                int ct = series[1].Snapshot().Length;
                Thread.Sleep(300);
                Application.DoEvents();
                Equal(cb, series[0].Snapshot().Length, "no synthetic frames after transition (B)");
                Equal(ct, series[1].Snapshot().Length, "no synthetic frames after transition (T)");
                S(form, "playbackActive", false);
            }
        }

        static void E14Dia03ReconnectGuards()
        {
            List<string> opens = new List<string>();
            List<MemoryTransport> transports = new List<MemoryTransport>();
            Func<string, ITransport> factory = name =>
            {
                lock (opens) opens.Add(name);
                MemoryTransport tr = new MemoryTransport(name);
                lock (transports) transports.Add(tr);
                return tr;
            };
            DeviceSession dev = new DeviceSession(factory);
            try
            {
                dev.Connect("COM1");
                transports[0].Feed(FullData() + "\n");
                Wait(() => dev.IsConnected, 2000);
                transports[0].Disconnect();
                Thread.Sleep(150);
                dev.Connect("COM2");
                transports[1].Feed(FullData() + "\n");
                Thread.Sleep(1300);
                Check(dev.PortName == "COM2", "manual B kept after reconnect window");
                Check(dev.IsConnected, "B still connected");
                int c1 = 0;
                lock (opens) { foreach (string n in opens) if (n == "COM1") c1++; }
                Equal(1, c1, "scheduled reconnect to A cancelled by manual B");
                transports[1].Disconnect();
                Thread.Sleep(150);
                dev.Stop();
                int before;
                lock (opens) before = opens.Count;
                Thread.Sleep(1100);
                lock (opens) Check(opens.Count == before, "no attempts after Stop during reconnect delay");
            }
            finally { dev.Stop(); }
        }

        static void E14Dia06PartialPublication()
        {
            DiagnosticsConfig cfg = Program.SyntheticConfig();
            string path = TempCsv();
            try
            {
                File.WriteAllText(path, "KEEP");
                CsvRecorder rec = new CsvRecorder(path, SessionInfo.Create("E14-DIA6", false), cfg);
                rec.Start();
                rec.SimulateWriteError = true;
                rec.EnqueueFrame(Parse(Sample('B', 1, 100, 5, 0, true, 0)));
                Check(!rec.Finish(5000), "write error must not succeed");
                Check(!rec.IsPublished, "not published on write error");
                Equal(0, rec.WrittenFrames, "counter only after successful write");
                Check(File.ReadAllText(path) == "KEEP", "existing target preserved on error");
                Check(File.Exists(path + ".partial"), "partial left for investigation");
            }
            finally { TryDelete(path); TryDelete(path + ".partial"); }

            string path2 = TempCsv();
            try
            {
                CsvRecorder rec2 = new CsvRecorder(path2, SessionInfo.Create("E14-DIA6", false), cfg);
                rec2.Start();
                rec2.EnqueueFrame(Parse("DIAGSTAT ch=B seq=1 t=100 valid=0 drop=0 noReady=0 perr=0 rej=0 v2i=0 maxgap=1 rev=7"));
                Check(rec2.Finish(5000), "writer clean finish");
                Check(rec2.IsCompleted, "writer completed");
                Check(!rec2.IsPublished, "zero valid SAMPLE not published");
                Equal(0, rec2.WrittenValidSamples, "no valid samples");
                Check(!File.Exists(path2), "target absent without valid SAMPLE");
                Check(File.Exists(path2 + ".partial"), "partial exists without valid SAMPLE");
            }
            finally { TryDelete(path2); TryDelete(path2 + ".partial"); }

            string path3 = TempCsv();
            try
            {
                CsvRecorder rec3 = new CsvRecorder(path3, SessionInfo.Create("E14-DIA6", false), cfg);
                rec3.Start();
                rec3.EnqueueFrame(Parse(Sample('B', 1, 100, 5, 0, true, 0)));
                Check(rec3.Finish(5000), "clean finish");
                Check(rec3.IsPublished, "published on clean finish");
                Check(File.Exists(path3) && !File.Exists(path3 + ".partial"), "partial moved to target");
                Equal(1, CsvPlayback.Load(path3).Frames.Count, "published file loads");
            }
            finally { TryDelete(path3); TryDelete(path3 + ".partial"); }

            string badPath = Path.Combine(Path.GetTempPath(), "diag-no-such-dir-" + Guid.NewGuid().ToString("N"), "x.csv");
            CsvRecorder rec4 = new CsvRecorder(badPath, SessionInfo.Create("E14-DIA6", false), cfg);
            bool threw = false;
            try { rec4.Start(); } catch (Exception) { threw = true; }
            Check(threw, "start failure surfaced");
            Check(!rec4.IsActive, "recorder not active after start failure");
        }

        static void E14Dia06AsyncStopAndSilence()
        {
            string path = TempCsv();
            try
            {
                using (MainForm form = new MainForm())
                {
                    MemoryTransport transport = new MemoryTransport("E14-DIA6B");
                    DeviceSession dev = new DeviceSession(name => transport);
                    S(form, "session", dev);
                    Call(form, "WireSession", dev);
                    dev.Connect("E14-DIA6B");
                    transport.Feed(FullData() + "\n");
                    WaitConfig(form, dev, 2000);
                    DiagnosticsConfig cfg = F<DiagnosticsConfig>(form, "config");
                    CsvRecorder rec = new CsvRecorder(path, SessionInfo.Create("E14-DIA6B", false, dev.CurrentGeneration), cfg);
                    rec.Generation = dev.CurrentGeneration;
                    rec.WriteDelayMs = 300;
                    rec.Start();
                    S(form, "recorder", rec);
                    for (int i = 1; i <= 3; i++) transport.Feed(Sample('B', (uint)i, (uint)(100 + i * 10), 100 + i, 0, true, 0) + "\n");
                    Wait(() => rec.WrittenFrames >= 1, 3000);
                    Stopwatch sw = Stopwatch.StartNew();
                    Call(form, "StopRecording");
                    sw.Stop();
                    Check(sw.ElapsedMilliseconds < 2000, "StopRecording does not block UI on slow writer");
                    Stopwatch w2 = Stopwatch.StartNew();
                    while (w2.ElapsedMilliseconds < 8000 && F<CsvRecorder>(form, "recorder") != null) { Application.DoEvents(); Thread.Sleep(10); }
                    Check(F<CsvRecorder>(form, "recorder") == null, "async finish finalized via UI timer");
                    Check(rec.IsPublished, "slow writer eventually published");
                    dev.Stop();
                }
            }
            finally { TryDelete(path); TryDelete(path + ".partial"); }

            string path2 = TempCsv();
            try
            {
                using (MainForm form = new MainForm())
                {
                    MemoryTransport transport = new MemoryTransport("E14-DIA6C");
                    DeviceSession dev = new DeviceSession(name => transport);
                    S(form, "session", dev);
                    Call(form, "WireSession", dev);
                    dev.Connect("E14-DIA6C");
                    transport.Feed(FullData() + "\n");
                    WaitConfig(form, dev, 2000);
                    DiagnosticsConfig cfg = F<DiagnosticsConfig>(form, "config");
                    CsvRecorder rec = new CsvRecorder(path2, SessionInfo.Create("E14-DIA6C", false, dev.CurrentGeneration), cfg);
                    rec.Generation = dev.CurrentGeneration;
                    rec.Start();
                    S(form, "recorder", rec);
                    transport.Feed(Sample('B', 1, 100, 5, 0, true, 0) + "\n");
                    Stopwatch w = Stopwatch.StartNew();
                    while (w.ElapsedMilliseconds < 4000 && rec.IsActive) { Application.DoEvents(); Thread.Sleep(10); }
                    Check(!rec.IsActive, "silence stops recording");
                    while (w.ElapsedMilliseconds < 6000 && F<CsvRecorder>(form, "recorder") != null) { Application.DoEvents(); Thread.Sleep(10); }
                    Check(rec.IsPublished, "silence-stopped file published");
                    dev.Stop();
                }
            }
            finally { TryDelete(path2); TryDelete(path2 + ".partial"); }
        }

        static void E14Dia05CsvStrictIncomplete()
        {
            string path = TempCsv();
            try
            {
                string utc = FormatUtil.Utc(new DateTime(2026, 12, 6, 12, 0, 0, DateTimeKind.Utc));
                Func<string, int, ulong, int, string, int, string> row = (ch, seq, unwrapped, raw, valid, hid) =>
                    "SAMPLE," + ch + "," + seq + ",100," + unwrapped + "," + raw + ",1,2," + hid + "," + valid + ",1,1,1,0,0,1," + utc;
                List<string> lines = new List<string>
                {
                    "# Racing Pedals Diagnostics CSV",
                    "# csv_format=1",
                    "# config_raw=" + Program.SyntheticConfig().RawLine,
                    "RECORD,CHANNEL,SEQ",
                    row("B", 1, 1000, 111, "1", 10),
                    row("X", 2, 1010, 112, "1", 10),
                    row("B", 3, 1020, 113, "2", 10),
                    row("B", 4, 1030, 114, "1", 70000),
                    row("B", 5, 500, 222, "1", 10),
                    row("T", 1, 1100, 333, "1", 10),
                    "SAMPLE,B,9,torn"
                };
                File.WriteAllLines(path, lines);
                SessionData data = CsvPlayback.Load(path);
                Equal(2, data.Frames.Count, "only good rows kept");
                Equal(111, data.Frames[0].Raw, "first good RAW unchanged");
                Equal(333, data.Frames[1].Raw, "throttle RAW unchanged");
                Equal(5, data.BadRows, "bad rows counted (X, valid, hid, non-monotonic, torn)");
                Check(data.Incomplete, "no footer => incomplete");
            }
            finally { TryDelete(path); }

            string path2 = TempCsv();
            try
            {
                string utc = FormatUtil.Utc(new DateTime(2026, 12, 6, 12, 0, 0, DateTimeKind.Utc));
                File.WriteAllLines(path2, new[]
                {
                    "# csv_format=1",
                    "# config_raw=" + Program.SyntheticConfig().RawLine,
                    "SAMPLE,B,1,100,1000,111,1,2,10,1,1,1,1,0,0,1," + utc,
                    "# session_end_utc=" + utc
                });
                SessionData data2 = CsvPlayback.Load(path2);
                Equal(1, data2.Frames.Count, "complete file frames");
                Equal(0, data2.BadRows, "complete file no bad rows");
                Check(!data2.Incomplete, "footer present and no bad rows => complete");
            }
            finally { TryDelete(path2); }
        }

        static void E14Dia05PlaybackTiming()
        {
            using (MainForm form = new MainForm())
            {
                SessionData data = new SessionData();
                ulong[] times = { 0, 30, 90 };
                for (int i = 0; i < 3; i++)
                {
                    DiagFrame f = new DiagFrame();
                    f.Channel = PedalChannel.Brake; f.Kind = FrameKind.Sample; f.Seq = (uint)(i + 1);
                    f.TimestampMs = (uint)times[i]; f.UnwrappedTimeMs = times[i]; f.Raw = 100 + i; f.Hid = 1000;
                    f.Valid = true; f.HostUtc = DateTime.UtcNow;
                    data.Frames.Add(f);
                }
                S(form, "playbackData", data);
                S(form, "playbackIndex", 0);
                Call(form, "TogglePlayback");
                F<System.Windows.Forms.Timer>(form, "playbackTimer").Stop();
                ChannelSeries[] series = F<ChannelSeries[]>(form, "series");
                Call(form, "PlaybackTimerTick", null, EventArgs.Empty);
                Equal(1, series[0].Snapshot().Length, "only first frame due at t0");
                Thread.Sleep(60);
                Call(form, "PlaybackTimerTick", null, EventArgs.Empty);
                Equal(2, series[0].Snapshot().Length, "second frame after 30ms due");
                Call(form, "TogglePlayback"); // пауза
                Thread.Sleep(120);
                Call(form, "PlaybackTimerTick", null, EventArgs.Empty);
                Equal(2, series[0].Snapshot().Length, "pause holds position");
                Call(form, "TogglePlayback"); // resume без catch-up
                F<System.Windows.Forms.Timer>(form, "playbackTimer").Stop();
                Call(form, "PlaybackTimerTick", null, EventArgs.Empty);
                Equal(2, series[0].Snapshot().Length, "no catch-up burst after resume");
                Thread.Sleep(80);
                Call(form, "PlaybackTimerTick", null, EventArgs.Empty);
                Equal(3, series[0].Snapshot().Length, "third frame at its recorded time");
                S(form, "playbackActive", false);
            }
        }

        static void E14Dia04ExerciseGuards()
        {
            ExerciseRunner free = new ExerciseRunner();
            free.Configure(ExerciseKind.Free, 0.5, 0, 1, 0, false, true, true);
            free.Start();
            Check(free.Phase == ExercisePhase.Running, "free running");
            Thread.Sleep(600);
            free.Tick(null);
            Equal(1, free.Results.Count, "free attempt finished");
            Check(!free.Results[0].Success && free.Results[0].Incomplete, "free without samples not successful");

            ExerciseRunner hold = new ExerciseRunner();
            hold.Configure(ExerciseKind.HoldPercent, 1, 50, 1, 0, false, true, true);
            hold.TolerancePercent = 2;
            hold.Start();
            hold.Tick(50);
            Thread.Sleep(1100);
            hold.Tick(100);
            Equal(1, hold.Results.Count, "hold finished");
            Check(hold.Results[0].Success, "boundary tick not counted");

            ExerciseRunner marked = new ExerciseRunner();
            marked.Configure(ExerciseKind.HoldPercent, 0.5, 50, 1, 0, false, true, true);
            marked.Start();
            marked.Tick(50);
            marked.MarkAttemptIncomplete();
            Thread.Sleep(600);
            marked.Tick(50);
            Equal(1, marked.Results.Count, "marked attempt finished");
            Check(!marked.Results[0].Success && marked.Results[0].Incomplete, "marked attempt not successful");

            using (MainForm form = new MainForm())
            {
                Call(form, "StartHid", true);
                ManualHidSource manual = F<ManualHidSource>(form, "manualHid");
                manual.Emit(65535, 0, Stopwatch.GetTimestamp(), DateTime.UtcNow);
                object pct = Call(form, "CurrentPercentForExercise");
                Check(pct != null && Math.Abs((double)pct - 100.0) < 0.01, "fresh HID percent");
                Call(form, "StopHid");
                Check(F<HostHidSample>(form, "lastHid") == null, "lastHid cleared on StopHid");
                Check(Call(form, "CurrentPercentForExercise") == null, "no percent after StopHid without DIAG");
                Call(form, "StartHid", true);
                manual.Emit(65535, 0, Stopwatch.GetTimestamp(), DateTime.UtcNow.AddSeconds(-2));
                Check(Call(form, "CurrentPercentForExercise") == null, "stale HID rejected");
                Call(form, "StopHid");
            }
        }

        static void E14Dia08HidSubscriptionSymmetry()
        {
            string path = TempCsv();
            try
            {
                using (MainForm form = new MainForm())
                {
                    CsvRecorder rec = new CsvRecorder(path, SessionInfo.Create("E14-DIA8", true), Program.SyntheticConfig());
                    rec.Start();
                    S(form, "recorder", rec);
                    for (int i = 0; i < 3; i++) { Call(form, "StartHid", true); Call(form, "StopHid"); }
                    Call(form, "StartHid", true);
                    ManualHidSource manual = F<ManualHidSource>(form, "manualHid");
                    manual.Emit(100, 200, Stopwatch.GetTimestamp(), DateTime.UtcNow);
                    Wait(() => rec.WrittenHidSamples >= 1, 2000);
                    Thread.Sleep(150);
                    Application.DoEvents();
                    Equal(1, rec.WrittenHidSamples, "exactly one HID record per emit after cycles");
                    rec.EnqueueFrame(Parse(Sample('B', 1, 100, 5, 0, true, 0)));
                    Call(form, "StopHid");
                    Check(rec.Finish(5000), "recorder finish");
                    Equal(1, CsvPlayback.Load(path).HidSamples.Count, "one HID sample in CSV");
                    S(form, "recorder", null);
                }
            }
            finally { TryDelete(path); TryDelete(path + ".partial"); }
        }

        static void TryDelete(string path)
        {
            try { if (File.Exists(path)) File.Delete(path); }
            catch (IOException) { }
        }
    }
}
