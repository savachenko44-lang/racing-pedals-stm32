using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;

namespace RacingPedals.Diagnostics.Core
{
    public enum ExerciseKind
    {
        Idle,
        SlowPressRelease,
        HoldPercent,
        FastPressRelease,
        SlowBrakeRelease,
        PartialThrottleHold,
        Free,
        ReleaseWithHold
    }

    public enum ExercisePhase { Idle, Prepare, Countdown, Running, Rest, Finished }

    public sealed class ExerciseDefinition
    {
        public ExerciseKind Kind;
        public string Name;
        public string Instruction;
        public double DefaultDuration;
        public double DefaultTarget;
        public int DefaultRepetitions;
        public bool UsesTarget;
        public bool UsesRepetitions;
        public bool UsesStartEnd;
        public double DefaultStartPercent;
        public double DefaultEndPercent;
        public double DefaultReleaseDuration;
        public double DefaultHoldDuration;
        public double DefaultRestDuration;

        public static ExerciseDefinition[] All()
        {
            return new[] {
                new ExerciseDefinition { Kind = ExerciseKind.Idle, Name = "Запись в покое",
                    Instruction = "Не нажимать педали. Записать сигнал в покое.",
                    DefaultDuration = 20, DefaultTarget = 0, DefaultRepetitions = 1,
                    DefaultRestDuration = 1.0 },
                new ExerciseDefinition { Kind = ExerciseKind.SlowPressRelease, Name = "Медленное нажатие и отпускание",
                    Instruction = "Медленно нажмите до 100% и так же медленно отпустите.",
                    DefaultDuration = 6, DefaultTarget = 100, DefaultRepetitions = 5, UsesRepetitions = true,
                    DefaultRestDuration = 1.0 },
                new ExerciseDefinition { Kind = ExerciseKind.HoldPercent, Name = "Удержание заданного процента",
                    Instruction = "Удерживайте указанный процент на протяжении упражнения.",
                    DefaultDuration = 15, DefaultTarget = 50, DefaultRepetitions = 5, UsesTarget = true, UsesRepetitions = true,
                    DefaultRestDuration = 1.0 },
                new ExerciseDefinition { Kind = ExerciseKind.FastPressRelease, Name = "Быстрые нажатия и отпускания",
                    Instruction = "Резко нажмите и резко отпустите педаль. Повторить заданное число раз.",
                    DefaultDuration = 1, DefaultTarget = 100, DefaultRepetitions = 10, UsesRepetitions = true,
                    DefaultRestDuration = 1.0 },
                new ExerciseDefinition { Kind = ExerciseKind.SlowBrakeRelease, Name = "Медленное отпускание тормоза со 100%",
                    Instruction = "Нажмите педаль до начального процента, затем медленно отпустите до 0%.",
                    DefaultDuration = 5, DefaultTarget = 100, DefaultRepetitions = 5, UsesTarget = true, UsesRepetitions = true,
                    DefaultRestDuration = 1.0 },
                new ExerciseDefinition { Kind = ExerciseKind.PartialThrottleHold, Name = "Удержание частичного газа",
                    Instruction = "Удерживайте частичное нажатие газа без резких изменений.",
                    DefaultDuration = 15, DefaultTarget = 30, DefaultRepetitions = 5, UsesTarget = true, UsesRepetitions = true,
                    DefaultRestDuration = 1.0 },
                new ExerciseDefinition { Kind = ExerciseKind.Free, Name = "Свободное упражнение",
                    Instruction = "Произвольные действия. Запись без целевой оценки.",
                    DefaultDuration = 30, DefaultTarget = 0, DefaultRepetitions = 1,
                    DefaultRestDuration = 1.0 },
                new ExerciseDefinition { Kind = ExerciseKind.ReleaseWithHold, Name = "Отпускание с удержанием",
                    Instruction = "Доведите педаль до начального процента, стабилизируйте, затем плавно отпустите до конечного и удерживайте.",
                    DefaultDuration = 5, DefaultTarget = 10, DefaultRepetitions = 5, UsesTarget = false, UsesRepetitions = true, UsesStartEnd = true,
                    DefaultStartPercent = 10, DefaultEndPercent = 0, DefaultReleaseDuration = 2, DefaultHoldDuration = 2, DefaultRestDuration = 2 }
            };
        }

        public static ExerciseDefinition Find(ExerciseKind kind)
        {
            foreach (ExerciseDefinition definition in All())
                if (definition.Kind == kind) return definition;
            return All()[0];
        }
    }

    public sealed class ExerciseAttemptResult
    {
        public int Index;
        public bool Success;
        public bool Practice;
        public double MeanError;
        public DateTime FinishedUtc;
        // E14.4 S5: попытка непригодна (нет отсчётов, разрыв, смена источника/поколения).
        public bool Incomplete;
    }

    // Управляемые физические упражнения. Целевое значение показывается
    // отдельно от текущего; режим без подсказки скрывает текущее значение.
    public sealed class ExerciseRunner
    {
        const double DefaultRestSeconds = 1.0;
        const double PrepareStabilizeSeconds = 0.4;

        readonly Stopwatch watch = new Stopwatch();
        readonly List<ExerciseAttemptResult> results = new List<ExerciseAttemptResult>();
        ExerciseDefinition definition = ExerciseDefinition.Find(ExerciseKind.Idle);
        ExercisePhase phase = ExercisePhase.Idle;
        int attemptIndex;
        double countdownRemaining;
        double elapsed;
        double errorSum;
        int errorCount;
        int countedSamples;
        bool attemptIncomplete;
        double prepareStableElapsed;

        public event Action<string> StateChanged;
        public event Action<ExerciseAttemptResult> AttemptFinished;

        public ExerciseRunner()
        {
            ApplyDefaults();
        }

        public ExerciseKind Kind { get { return definition.Kind; } }
        public ExerciseDefinition Definition { get { return definition; } }
        public ExercisePhase Phase { get { return phase; } }
        public int AttemptIndex { get { return attemptIndex; } }
        public int AttemptCount { get { return repetitions; } }
        public IList<ExerciseAttemptResult> Results { get { return results; } }
        public double CountdownRemaining { get { return countdownRemaining; } }
        public double Elapsed { get { return elapsed; } }
        public double Remaining { get { return Math.Max(0, CurrentDuration() - elapsed); } }
        public double TargetPercent { get { return TargetAt(elapsed); } }
        public double Duration { get { return CurrentDuration(); } }
        public string Instruction { get { return definition.Instruction; } }
        public bool ShowCurrentValue { get; set; }
        public bool VisualHint { get; set; }
        public bool Practice { get; set; }
        public double TolerancePercent { get; set; }

        public double StartPercent { get { return startPercent; } }
        public double EndPercent { get { return endPercent; } }
        public double ReleaseDuration { get { return releaseDuration; } }
        public double HoldDuration { get { return holdDuration; } }
        public double RestDuration { get { return restDurationSec; } }
        public double PrepareStableRemaining { get { return Math.Max(0, PrepareStabilizeSeconds - prepareStableElapsed); } }
        public double RestElapsed { get { return phase == ExercisePhase.Rest ? watch.Elapsed.TotalSeconds : 0; } }
        public double RestRemaining { get { return Math.Max(0, restDurationSec - RestElapsed); } }

        double duration;
        double target;
        int repetitions;
        double countdown;
        double startPercent;
        double endPercent;
        double releaseDuration;
        double holdDuration;
        double restDurationSec;

        void ApplyDefaults()
        {
            duration = definition.DefaultDuration;
            target = definition.DefaultTarget;
            repetitions = Math.Max(1, definition.DefaultRepetitions);
            countdown = 3;
            startPercent = definition.DefaultStartPercent;
            endPercent = definition.DefaultEndPercent;
            releaseDuration = definition.DefaultReleaseDuration > 0 ? definition.DefaultReleaseDuration : 2;
            holdDuration = definition.DefaultHoldDuration > 0 ? definition.DefaultHoldDuration : 2;
            restDurationSec = definition.DefaultRestDuration > 0 ? definition.DefaultRestDuration : DefaultRestSeconds;
            ShowCurrentValue = true;
            VisualHint = true;
            Practice = false;
            TolerancePercent = 2;
        }

        public void Configure(ExerciseKind kind, double newDuration, double newTarget,
            int newRepetitions, double newCountdown, bool practice, bool visualHint, bool showValue)
        {
            definition = ExerciseDefinition.Find(kind);
            duration = Math.Max(0.5, newDuration);
            target = Math.Min(100, Math.Max(0, newTarget));
            repetitions = Math.Max(1, newRepetitions);
            countdown = Math.Max(0, newCountdown);
            startPercent = definition.DefaultStartPercent;
            endPercent = definition.DefaultEndPercent;
            releaseDuration = definition.DefaultReleaseDuration > 0 ? definition.DefaultReleaseDuration : Math.Max(0.5, newDuration);
            holdDuration = definition.DefaultHoldDuration > 0 ? definition.DefaultHoldDuration : 0;
            restDurationSec = definition.DefaultRestDuration > 0 ? definition.DefaultRestDuration : DefaultRestSeconds;
            if (kind == ExerciseKind.SlowBrakeRelease)
            {
                startPercent = target;
                endPercent = 0;
                releaseDuration = Math.Max(0.5, newDuration);
                holdDuration = 0;
            }
            Practice = practice;
            VisualHint = visualHint;
            ShowCurrentValue = showValue;
        }

        public void ConfigureReleaseWithHold(ExerciseKind kind, double newStartPercent, double newEndPercent,
            double newReleaseDuration, double newHoldDuration, double newRestDuration,
            int newRepetitions, double newCountdown, bool practice, bool visualHint, bool showValue)
        {
            definition = ExerciseDefinition.Find(kind);
            startPercent = Math.Min(100, Math.Max(0, newStartPercent));
            endPercent = Math.Min(100, Math.Max(0, newEndPercent));
            releaseDuration = Math.Max(0.5, newReleaseDuration);
            holdDuration = Math.Max(0, newHoldDuration);
            restDurationSec = Math.Max(0, newRestDuration);
            duration = Math.Max(0.5, releaseDuration + holdDuration);
            target = startPercent;
            repetitions = Math.Max(1, newRepetitions);
            countdown = Math.Max(0, newCountdown);
            Practice = practice;
            VisualHint = visualHint;
            ShowCurrentValue = showValue;
        }

        public void Start()
        {
            results.Clear();
            attemptIndex = 0;
            BeginAttempt();
        }

        public void Repeat()
        {
            Start();
        }

        public void Stop()
        {
            watch.Stop();
            phase = ExercisePhase.Idle;
            countdownRemaining = 0;
            elapsed = 0;
            prepareStableElapsed = 0;
            Notify("Упражнение остановлено");
        }

        public bool Cancel()
        {
            if (phase == ExercisePhase.Idle || phase == ExercisePhase.Finished) return false;
            Stop();
            Notify("Упражнение отменено");
            return true;
        }

        // E14.4 S5: внешняя причина непригодности попытки (смена источника/
        // поколения, разрыв данных) — попытка не получит успешную оценку.
        public void MarkAttemptIncomplete()
        {
            attemptIncomplete = true;
        }

        void BeginAttempt()
        {
            attemptIndex++;
            elapsed = 0;
            errorSum = 0;
            errorCount = 0;
            countedSamples = 0;
            attemptIncomplete = false;
            countdownRemaining = countdown;
            prepareStableElapsed = 0;
            if (NeedsPreparePhase())
            {
                phase = ExercisePhase.Prepare;
                watch.Restart();
                Notify("Попытка " + attemptIndex + " из " + repetitions +
                    (Practice ? " (тренировочная)" : "") + ": подготовка — доведите до " +
                    startPercent.ToString("0.0", CultureInfo.InvariantCulture) + "%");
            }
            else
            {
                phase = countdown > 0 ? ExercisePhase.Countdown : ExercisePhase.Running;
                watch.Restart();
                Notify("Попытка " + attemptIndex + " из " + repetitions +
                    (Practice ? " (тренировочная)" : "") + ": " + definition.Name);
            }
        }

        bool NeedsPreparePhase()
        {
            return definition.Kind == ExerciseKind.ReleaseWithHold ||
                   definition.Kind == ExerciseKind.SlowBrakeRelease;
        }

        double CurrentDuration()
        {
            if (definition.Kind == ExerciseKind.ReleaseWithHold)
                return Math.Max(0.5, releaseDuration + holdDuration);
            return Math.Max(0.5, duration);
        }

        // actualPercent —current значение из Windows HID, если доступно, иначе
        // расчётное hid из кадра; источник отображается отдельно в интерфейсе.
        public bool Tick(double? actualPercent)
        {
            if (phase == ExercisePhase.Idle || phase == ExercisePhase.Finished) return false;
            double seconds = watch.Elapsed.TotalSeconds;
            if (phase == ExercisePhase.Prepare)
            {
                bool ready = actualPercent.HasValue &&
                    Math.Abs(actualPercent.Value - startPercent) <= TolerancePercent;
                if (ready)
                {
                    prepareStableElapsed += seconds - prepareLastSeconds;
                }
                else
                {
                    prepareStableElapsed = 0;
                }
                prepareLastSeconds = seconds;
                if (prepareStableElapsed >= PrepareStabilizeSeconds)
                {
                    prepareStableElapsed = 0;
                    prepareLastSeconds = 0;
                    if (countdown > 0)
                    {
                        phase = ExercisePhase.Countdown;
                        countdownRemaining = countdown;
                        watch.Restart();
                        Notify("Начальная позиция достигнута: удерживайте " +
                            startPercent.ToString("0.0", CultureInfo.InvariantCulture) + "%");
                    }
                    else
                    {
                        phase = ExercisePhase.Running;
                        elapsed = 0;
                        watch.Restart();
                        Notify("Начало попытки " + attemptIndex);
                    }
                    return true;
                }
                return false;
            }
            if (phase == ExercisePhase.Countdown)
            {
                double remaining = countdown - seconds;
                bool changed = Math.Ceiling(remaining) != Math.Ceiling(countdownRemaining);
                countdownRemaining = Math.Max(0, remaining);
                if (remaining <= 0)
                {
                    phase = ExercisePhase.Running;
                    elapsed = 0;
                    watch.Restart();
                    Notify("Начало попытки " + attemptIndex);
                    return true;
                }
                return changed;
            }
            if (phase == ExercisePhase.Rest)
            {
                if (seconds >= restDurationSec)
                {
                    BeginAttempt();
                    return true;
                }
                return false;
            }

            elapsed = seconds;
            double currentDuration = CurrentDuration();
            // E14.4 S5: граничный тик не учитывается (фаза следующего периода
            // FastPressRelease не должна попадать в завершённую попытку).
            if (actualPercent.HasValue && elapsed < currentDuration)
            {
                countedSamples++;
                if (definition.Kind != ExerciseKind.Free)
                {
                    double error = Math.Abs(actualPercent.Value - TargetAt(elapsed));
                    errorSum += error;
                    errorCount++;
                }
            }
            if (elapsed >= currentDuration)
            {
                ExerciseAttemptResult result = new ExerciseAttemptResult();
                result.Index = attemptIndex;
                result.Practice = Practice;
                result.MeanError = errorCount == 0 ? 0 : errorSum / errorCount;
                // Нет пригодных отсчётов или попытка помечена непригодной — не успех,
                // включая Free (E14.4 S5/DIA-04).
                result.Incomplete = attemptIncomplete || countedSamples == 0;
                result.Success = !result.Incomplete &&
                    (definition.Kind == ExerciseKind.Free || result.MeanError <= TolerancePercent);
                result.FinishedUtc = DateTime.UtcNow;
                results.Add(result);
                if (AttemptFinished != null) AttemptFinished(result);
                Notify("Попытка " + attemptIndex + ": " + (result.Success ? "успешно" : "неудачно") +
                    ", среднее отклонение " + result.MeanError.ToString("0.0", CultureInfo.InvariantCulture) + "%" +
                    (result.Incomplete ? " (неполные данные)" : ""));
                if (attemptIndex >= repetitions)
                {
                    phase = ExercisePhase.Finished;
                    watch.Stop();
                    Notify("Упражнение завершено");
                }
                else
                {
                    phase = ExercisePhase.Rest;
                    watch.Restart();
                }
                return true;
            }
            return false;
        }

        double prepareLastSeconds;

        public double TargetAt(double seconds)
        {
            double d = Math.Max(0.5, duration);
            switch (definition.Kind)
            {
                case ExerciseKind.Idle: return 0;
                case ExerciseKind.SlowPressRelease:
                {
                    double half = d / 2.0;
                    if (seconds <= half) return target * Math.Min(1.0, seconds / half);
                    return target * Math.Max(0.0, 1.0 - (seconds - half) / half);
                }
                case ExerciseKind.FastPressRelease:
                    return (seconds % d) < d / 2.0 ? target : 0;
                case ExerciseKind.SlowBrakeRelease:
                    return startPercent * (1.0 - Math.Min(1.0, seconds / Math.Max(0.5, releaseDuration > 0 ? releaseDuration : d)));
                case ExerciseKind.ReleaseWithHold:
                {
                    if (seconds <= releaseDuration)
                    {
                        double t = releaseDuration <= 0 ? 1.0 : Math.Min(1.0, seconds / releaseDuration);
                        return startPercent + (endPercent - startPercent) * t;
                    }
                    return endPercent;
                }
                case ExerciseKind.Free: return 0;
                default: return target;
            }
        }

        public double PrepareTargetPercent()
        {
            if (definition.Kind == ExerciseKind.ReleaseWithHold || definition.Kind == ExerciseKind.SlowBrakeRelease)
                return startPercent;
            if (definition.Kind == ExerciseKind.FastPressRelease)
                return 0;
            return target;
        }

        void Notify(string text)
        {
            if (StateChanged != null) StateChanged(text);
        }
    }
}
