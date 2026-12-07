using System;
using System.Collections.Generic;
using System.Globalization;

namespace RacingPedals.Diagnostics.Core
{
    // E13.3 (M-04): явные режимы источника данных. Отключённый контроллер не
    // становится автоматически synthetic/playback.
    public enum DataSourceMode { None, Live, Synthetic, Playback }

    // E13.3 (H-01): строгая проверка полного корректного DATA текущего
    // подключения. Проверяется фактическое присутствие и валидность полей в
    // сырой строке, а не значения по умолчанию после парсинга. Семантические
    // сочетания калибровки (span/zero/rangeValid) гейт НЕ перепроверяет —
    // это ответственность прошивки; правила совместимости воспроизведения
    // старых CSV не меняются.
    public static class LiveConfigValidator
    {
        static readonly string[] Required =
        {
            "ver", "proto",
            "zB", "sB", "dB", "cB", "rawB", "axB", "rejB",
            "zT", "sT", "dT", "cT", "rawT", "axT", "rejT",
            "validB", "validT", "customB", "customT",
            "cs", "szB", "ssB", "szT", "ssT", "axmax",
            // R5: полный снимок E14.2 обязателен в live-DATA.
            "calapi", "saved", "known", "maxknown", "gen", "flash", "rev"
        };

        public static bool Validate(string rawLine, out string reason)
        {
            reason = null;
            if (string.IsNullOrEmpty(rawLine) || !rawLine.StartsWith("DATA ", StringComparison.Ordinal))
            {
                reason = "нет ответа DATA";
                return false;
            }

            Dictionary<string, string> fields = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (string token in rawLine.Substring(5).Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries))
            {
                int eq = token.IndexOf('=');
                if (eq <= 0) { reason = "поле без '=': " + token; return false; }
                string key = token.Substring(0, eq);
                if (fields.ContainsKey(key)) { reason = "дублирующееся поле: " + key; return false; }
                fields[key] = token.Substring(eq + 1);
            }

            foreach (string key in Required)
                if (!fields.ContainsKey(key)) { reason = "отсутствует поле: " + key; return false; }

            string ver, proto;
            if (!fields.TryGetValue("ver", out ver) || !DiagnosticsConfig.IsVersion(ver))
            { reason = "неверный ver"; return false; }
            if (!fields.TryGetValue("proto", out proto) || proto != TelemetryReader.SupportedProtocol)
            { reason = "несовместимый proto"; return false; }

            int axmax;
            if (!Int(fields, "axmax", out axmax) || axmax != DiagnosticsConfig.AxisMax)
            { reason = "неверный axmax"; return false; }

            int vB, vT;
            if (!Int(fields, "validB", out vB) || (vB != 0 && vB != 1) ||
                !Int(fields, "validT", out vT) || (vT != 0 && vT != 1))
            { reason = "неверная валидность"; return false; }

            int dB, dT, cB, cT, cs;
            if (!Int(fields, "dB", out dB) || dB < 0 || dB > 30) { reason = "неверный dB"; return false; }
            if (!Int(fields, "dT", out dT) || dT < 0 || dT > 30) { reason = "неверный dT"; return false; }
            if (!Int(fields, "cB", out cB) || cB < 0 || cB > 4) { reason = "неверный cB"; return false; }
            if (!Int(fields, "cT", out cT) || cT < 0 || cT > 4) { reason = "неверный cT"; return false; }
            if (!Int(fields, "cs", out cs) || cs < 0 || cs > 2) { reason = "неверный cs"; return false; }

            int calapi, saved, known, maxknown, gen, flash;
            uint rev;
            if (!Int(fields, "calapi", out calapi) || calapi != 1) { reason = "неверный calapi"; return false; }
            if (!Int(fields, "saved", out saved) || (saved != 0 && saved != 1)) { reason = "неверный saved"; return false; }
            if (!Int(fields, "known", out known) || known < 0 || known > 3) { reason = "неверный known"; return false; }
            if (!Int(fields, "maxknown", out maxknown) || maxknown < 0 || maxknown > 3) { reason = "неверный maxknown"; return false; }
            if (!Int(fields, "gen", out gen) || gen < 0 || gen > 65535) { reason = "неверный gen"; return false; }
            if (!Int(fields, "flash", out flash) || (flash != 0 && flash != 1)) { reason = "неверный flash"; return false; }
            if (!UInt(fields, "rev", out rev)) { reason = "неверный rev"; return false; }
            if ((cs == 1 && saved != 1) || (saved == 0 && (known != 0 || maxknown != 0 || gen != 0)))
            { reason = "несогласованный снимок cs/saved/gen"; return false; }
            // R5: q/a — оба или ни одного, оба uint.
            bool hasQ = fields.ContainsKey("q"), hasA = fields.ContainsKey("a");
            uint qa;
            if (hasQ != hasA || (hasQ && (!UInt(fields, "q", out qa) || !UInt(fields, "a", out qa))))
            { reason = "неверная пара q/a"; return false; }
            // R5: достижимые суммы zero+span обеих пар (зеркало RawLimit=8000000).
            int zBv, sBv, zTv, sTv, szBv, ssBv, szTv, ssTv;
            Int(fields, "zB", out zBv); Int(fields, "sB", out sBv);
            Int(fields, "zT", out zTv); Int(fields, "sT", out sTv);
            Int(fields, "szB", out szBv); Int(fields, "ssB", out ssBv);
            Int(fields, "szT", out szTv); Int(fields, "ssT", out ssTv);
            long t1 = (long)zBv + sBv, t2 = (long)zTv + sTv, t3 = (long)szBv + ssBv, t4 = (long)szTv + ssTv;
            const long rawLimit = 8000000;
            if (!(t1 > -rawLimit && t1 < rawLimit && t2 > -rawLimit && t2 < rawLimit &&
                  t3 > -rawLimit && t3 < rawLimit && t4 > -rawLimit && t4 < rawLimit))
            { reason = "недостижимая сумма zero+span"; return false; }

            int axB, axT;
            if (!Int(fields, "axB", out axB) || axB < 0 || axB > 65535) { reason = "неверный axB"; return false; }
            if (!Int(fields, "axT", out axT) || axT < 0 || axT > 65535) { reason = "неверный axT"; return false; }

            foreach (string key in new[] { "zB", "sB", "rawB", "zT", "sT", "rawT", "szB", "ssB", "szT", "ssT" })
            {
                int value;
                if (!Int(fields, key, out value)) { reason = "неверный " + key; return false; }
            }

            // E14.4 S1 (DIA-01): зеркало rangeValid прошивки — достижимые span/zero
            // сохранённых и эффективных пар; один лишь ноль span не подтверждён.
            foreach (string key in new[] { "sB", "sT", "ssB", "ssT" })
            {
                int value;
                Int(fields, key, out value);
                if (value < 1000 || value > 10000000) { reason = "span вне диапазона: " + key; return false; }
            }
            foreach (string key in new[] { "zB", "zT", "szB", "szT" })
            {
                int value;
                Int(fields, key, out value);
                if (value <= -8000000 || value >= 8000000) { reason = "zero вне диапазона: " + key; return false; }
            }

            foreach (string key in new[] { "rejB", "rejT" })
            {
                uint value;
                if (!UInt(fields, key, out value)) { reason = "неверный " + key; return false; }
            }

            if (!Points(fields, "customB", out reason)) return false;
            if (!Points(fields, "customT", out reason)) return false;

            reason = null;
            return true;
        }

        static bool Int(Dictionary<string, string> fields, string key, out int value)
        {
            value = 0;
            string text;
            return fields.TryGetValue(key, out text) &&
                int.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out value);
        }

        static bool UInt(Dictionary<string, string> fields, string key, out uint value)
        {
            value = 0;
            string text;
            return fields.TryGetValue(key, out text) &&
                uint.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out value);
        }

        static bool Points(Dictionary<string, string> fields, string key, out string reason)
        {
            reason = null;
            string text;
            if (!fields.TryGetValue(key, out text)) { reason = "отсутствует поле: " + key; return false; }
            string[] parts = text.Split(',');
            if (parts.Length != 9) { reason = key + ": не 9 точек"; return false; }
            foreach (string part in parts)
            {
                int value;
                if (!int.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out value) ||
                    value < 0 || value > 65535)
                { reason = key + ": точка вне 0..65535"; return false; }
            }
            return true;
        }
    }

    // E13.3 (Q5): гейт live-записи. Synthetic — существующий тестовый механизм;
    // Playback/None — запись запрещена.
    public static class RecordingGate
    {
        public static bool Evaluate(DataSourceMode mode, bool hasSession, bool sessionConnected,
            DiagnosticsConfig config, bool configFromCurrentSession, string rawLine, out string reason)
        {
            reason = null;
            if (mode == DataSourceMode.Synthetic) return true;
            if (mode == DataSourceMode.Playback) { reason = "запись воспроизведения запрещена"; return false; }
            if (mode != DataSourceMode.Live) { reason = "нет источника данных"; return false; }

            if (!hasSession || !sessionConnected) { reason = "нет подключения"; return false; }
            if (config == null || !configFromCurrentSession)
            { reason = "нет актуальной конфигурации текущего подключения"; return false; }
            if (config.ProtocolVersion != TelemetryReader.SupportedProtocol)
            { reason = "несовместимый протокол"; return false; }
            if (config.Axmax != DiagnosticsConfig.AxisMax)
            { reason = "несовместимый диапазон оси"; return false; }
            if (!LiveConfigValidator.Validate(rawLine, out reason)) return false;

            reason = null;
            return true;
        }
    }
}