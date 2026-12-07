using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace SPI.Twamp.Server.Parser
{

    /// <summary>
    /// Разбор текстового вывода утилиты twping в структурированную статистику
    /// и формирование CSV-отчёта.
    /// </summary>
    public static partial class TwPingParser
    {
        /// <summary>
        /// Возвращает значение первой непустой группы из перечисленных.
        /// Нужен, когда шаблон описывает две подписи одной величины (английскую
        /// и русскую) и заполняется только одна ветвь.
        /// </summary>
        private static string First(Match match, params int[] groups)
        {
            foreach (int g in groups)
            {
                if (match.Groups[g].Success && match.Groups[g].Value.Length > 0)
                {
                    return match.Groups[g].Value;
                }
            }

            return string.Empty;
        }

        private static string? Extract(string text, string pattern)
        {
            Match m = Regex.Match(text, pattern, RegexOptions.Multiline);
            return m.Success ? m.Groups[1].Value : null;
        }

        /// <summary>
        /// Разбирает один блок вывода twping в объект статистики.
        /// </summary>
        /// <param name="text">Текст вывода зонда.</param>
        /// <param name="error">Текст ошибок зонда (при наличии).</param>
        /// <param name="id">Идентификатор задачи.</param>
        /// <returns>Заполненная статистика сеанса.</returns>
        public static TwPingStats Parse(string? text, string? error, Guid? id)
        {
            TwPingStats stats = new() { Id = id };

            if (!string.IsNullOrEmpty(text))
            {
                CultureInfo culture = CultureInfo.InvariantCulture;
                ParseEndpoints(text, stats);
                ParseSession(text, stats, culture);
                ParseDelays(text, stats, culture);
                ParseJitterAndHops(text, stats, culture);
            }

            if (!string.IsNullOrEmpty(error))
            {
                stats.Errors = error.Replace("twping: ", "");
            }
            return stats;
        }

        /// <summary>Разбирает вещественное число или возвращает <c>null</c>, если значение не распознано.</summary>
        private static double? Num(string value, CultureInfo culture) =>
            double.TryParse(value, NumberStyles.Any, culture, out double v) ? v : null;

        /// <summary>Разбирает целое число или возвращает <c>null</c>.</summary>
        private static int? Int(string value) => int.TryParse(value, out int v) ? v : null;

        /// <summary>Источник/получатель и идентификатор сеанса (SID).</summary>
        private static void ParseEndpoints(string text, TwPingStats stats)
        {
            Match ft = RegExHeader().Match(text);
            if (ft.Success)
            {
                stats.FromHost = ft.Groups[1].Value;
                stats.FromPort = Int(ft.Groups[2].Value);
                stats.ToHost = ft.Groups[3].Value;
                stats.ToPort = Int(ft.Groups[4].Value);
            }

            stats.Sid = Extract(text, @"SID:\s*([a-fA-F0-9]+)");
        }

        /// <summary>Время первого/последнего пакета и счётчики отправлено/потеряно/процент потерь.</summary>
        private static void ParseSession(string text, TwPingStats stats, CultureInfo culture)
        {
            if (DateTime.TryParse(Extract(text, @"(?:first|первый):\s*([0-9T:\.\-]+)"), culture, DateTimeStyles.None, out DateTime first))
            {
                stats.First = first;
            }

            if (DateTime.TryParse(Extract(text, @"(?:last|последний):\s*([0-9T:\.\-]+)"), culture, DateTimeStyles.None, out DateTime last))
            {
                stats.Last = last;
            }

            Match sentLost = RegExSendLoss().Match(text);
            if (sentLost.Success)
            {
                // Счётчики стоят в разных группах: 1–2 в английском выводе,
                // 3–4 в русском — сработала та ветвь шаблона, что подошла.
                stats.Sent = Int(First(sentLost, 1, 3));
                stats.Lost = Int(First(sentLost, 2, 4));
                stats.LossPercent = Num(sentLost.Groups[5].Value, culture);
            }
        }

        /// <summary>Задержки: круговая (RTT), прямая, обратная и время обработки на отражателе.</summary>
        private static void ParseDelays(string text, TwPingStats stats, CultureInfo culture)
        {
            Match rtt = RegExRtt().Match(text);
            if (rtt.Success)
            {
                stats.RttMin = Num(rtt.Groups[1].Value, culture);
                stats.RttMedian = Num(rtt.Groups[2].Value, culture);
                stats.RttMax = Num(rtt.Groups[3].Value, culture);
            }

            Match send = RegExSendTime().Match(text);
            if (send.Success)
            {
                stats.SendMin = Num(send.Groups[1].Value, culture);
                stats.SendMedian = Num(send.Groups[2].Value, culture);
                stats.SendMax = Num(send.Groups[3].Value, culture);
            }

            Match reflect = RegExDateTime().Match(text);
            if (reflect.Success)
            {
                stats.ReflectMin = Num(reflect.Groups[1].Value, culture);
                stats.ReflectMedian = Num(reflect.Groups[2].Value, culture);
                stats.ReflectMax = Num(reflect.Groups[3].Value, culture);
            }

            Match proc = RegExReflector().Match(text);
            if (proc.Success)
            {
                stats.ReflectProcMin = Num(proc.Groups[1].Value, culture);
                stats.ReflectProcMax = Num(proc.Groups[2].Value, culture);
            }
        }

        /// <summary>Джиттеры (двусторонний/прямой/обратный) и количество переходов (hops).</summary>
        private static void ParseJitterAndHops(string text, TwPingStats stats, CultureInfo culture)
        {
            stats.TwoWayJitter = Num(Extract(text, @"(?:two-way jitter|джиттер \(двусторонний\)) = ([\d\.]+)") ?? "", culture);
            stats.SendJitter = Num(Extract(text, @"(?:send jitter|джиттер \(до отражателя\)) = ([\d\.]+)") ?? "", culture);
            stats.ReflectJitter = Num(Extract(text, @"(?:reflect jitter|джиттер \(от отражателя\)) = ([\d\.]+)") ?? "", culture);
            stats.SendHops = Int(Extract(text, @"(?:send hops|число хопов \(до отражателя\)) = (\d+)") ?? "");
            stats.ReflectHops = Int(Extract(text, @"(?:reflect hops|число хопов \(от отражателя\)) = (\d+)") ?? "");
        }


        /// <summary>
        /// Разбирает вывод, содержащий несколько блоков статистики (по числу сеансов).
        /// </summary>
        /// <param name="input">Полный текст вывода зонда.</param>
        /// <param name="error">Текст ошибок зонда (при наличии).</param>
        /// <param name="id">Идентификатор задачи.</param>
        /// <returns>Список статистик по каждому найденному блоку.</returns>
        public static List<TwPingStats> ParseMany(string? input, string? error, Guid? id)
        {
            List<TwPingStats> list = [];

            if (!string.IsNullOrEmpty(input))
            {
                List<string> blocks = [.. RegExMultiLine().Split(input).Where(b => b.Contains("SID:"))];

                foreach (string block in blocks)
                {
                    try
                    {
                        list.Add(Parse(block, error, id));
                    }
                    catch (Exception)
                    {
                        // Битый блок пропускаем, чтобы не потерять остальные корректные сеансы.
                    }
                }
            }

            // Блоков twping не нашлось (например, вывод ping или прерванный замер),
            // но есть текст ошибки — фиксируем его отдельной строкой отчёта,
            // чтобы ответ можно было идентифицировать по строке вызова.
            if (list.Count == 0 && !string.IsNullOrEmpty(error))
            {
                list.Add(Parse(null, error, id));
            }

            return list;
        }

        /// <summary>
        /// Экранирует значение для CSV (кавычки и разделители).
        /// </summary>
        /// <param name="value">Исходное значение.</param>
        /// <returns>Значение, безопасное для вставки в CSV.</returns>
        public static string CsvEscape(string? value) => CsvEscape(value, ',');

        private static string CsvEscape(string? value, char columnSeparator)
        {
            if (value == null)
            {
                return "";
            }

            bool mustQuote =
                value.Contains(columnSeparator) ||
                value.Contains(',') ||
                value.Contains(';') ||
                value.Contains('"') ||
                value.Contains('\n') ||
                value.Contains('\r');

            string escaped = value.Replace("\"", "\"\"");

            return mustQuote ? $"\"{escaped}\"" : escaped;
        }

        /// <summary>Сообщение для запроса с недопустимым разделителем колонок CSV.</summary>
        public const string InvalidCsvSeparatorMessage =
            "Параметр separator должен содержать один символ. Двойная кавычка, CR и LF недопустимы.";

        /// <summary>Разбирает разделитель колонок CSV. Если параметр отсутствует, используется точка с запятой.</summary>
        public static bool TryParseCsvColumnSeparator(string? value, out char separator)
        {
            if (value is null)
            {
                separator = ';';
                return true;
            }

            return char.TryParse(value, out separator) && IsCsvColumnSeparator(separator);
        }

        private static bool IsCsvColumnSeparator(char separator) => separator is not ('"' or '\r' or '\n');

        internal static string JoinCsvFields(char columnSeparator, params string?[] values)
        {
            if (!IsCsvColumnSeparator(columnSeparator))
                throw new ArgumentException(InvalidCsvSeparatorMessage, nameof(columnSeparator));

            return string.Join(columnSeparator.ToString(), values.Select(value => CsvEscape(value, columnSeparator)));
        }


        /// <summary>
        /// Форматирует число с заданным десятичным разделителем.
        /// </summary>
        /// <param name="value">Значение.</param>
        /// <param name="decimalSeparator">Десятичный разделитель.</param>
        /// <returns>Строковое представление числа (или пустая строка для null).</returns>
        public static string FormatNumber(double? value, char decimalSeparator)
        {
            if (value == null)
            {
                return "";
            }

            string s = value.Value.ToString(CultureInfo.InvariantCulture);

            if (decimalSeparator != '.')
            {
                s = s.Replace('.', decimalSeparator);
            }

            return s;
        }


        /// <summary>
        /// Возвращает строку заголовка CSV-отчёта.
        /// </summary>
        /// <param name="columnSeparator">Разделитель колонок.</param>
        public static string CsvHeader(char columnSeparator) =>
            JoinCsvFields(columnSeparator, "Started", "Title", "Id", "Mode", "CallLine",
            "FromHost", "FromPort", "ToHost", "ToPort", "SID", "First", "Last", "Sent", "Lost", "LossPercent",
            "RttMin", "RttMedian", "RttMax", "SendMin", "SendMedian", "SendMax",
            "ReflectMin", "ReflectMedian", "ReflectMax", "ReflectProcMin", "ReflectProcMax",
            "TwoWayJitter", "SendJitter", "ReflectJitter", "SendHops", "ReflectHops", "Errors");

        /// <summary>
        /// Формирует одну строку CSV-отчёта из статистики (для потоковой выгрузки).
        /// </summary>
        /// <param name="s">Статистика сеанса.</param>
        /// <param name="columnSeparator">Разделитель колонок.</param>
        /// <param name="decimalSeparator">Десятичный разделитель чисел.</param>
        public static string ToCsvLine(TwPingStats s, char columnSeparator, char decimalSeparator) =>
            JoinCsvFields(columnSeparator,
            s.Started?.ToString("dd.MM.yyyy HH.mm.ss", CultureInfo.InvariantCulture),
            s.Title,
            s.Id?.ToString(),
            s.Mode,
            s.CallLine,
            s.FromHost,
            s.FromPort?.ToString(),
            s.ToHost,
            s.ToPort?.ToString(),
            s.Sid,
            s.First?.ToString("o"),
            s.Last?.ToString("o"),
            s.Sent?.ToString(),
            s.Lost?.ToString(),
            FormatNumber(s.LossPercent, decimalSeparator),
            FormatNumber(s.RttMin, decimalSeparator),
            FormatNumber(s.RttMedian, decimalSeparator),
            FormatNumber(s.RttMax, decimalSeparator),
            FormatNumber(s.SendMin, decimalSeparator),
            FormatNumber(s.SendMedian, decimalSeparator),
            FormatNumber(s.SendMax, decimalSeparator),
            FormatNumber(s.ReflectMin, decimalSeparator),
            FormatNumber(s.ReflectMedian, decimalSeparator),
            FormatNumber(s.ReflectMax, decimalSeparator),
            FormatNumber(s.ReflectProcMin, decimalSeparator),
            FormatNumber(s.ReflectProcMax, decimalSeparator),
            FormatNumber(s.TwoWayJitter, decimalSeparator),
            FormatNumber(s.SendJitter, decimalSeparator),
            FormatNumber(s.ReflectJitter, decimalSeparator),
            s.SendHops?.ToString(),
            s.ReflectHops?.ToString(),
            s.Errors);

        /// <summary>
        /// Формирует CSV-таблицу из набора статистик (с заголовком).
        /// </summary>
        /// <param name="stats">Набор статистик.</param>
        /// <param name="columnSeparator">Разделитель колонок.</param>
        /// <param name="decimalSeparator">Десятичный разделитель чисел.</param>
        /// <returns>Готовое содержимое CSV.</returns>
        public static string ToCsv(IEnumerable<TwPingStats> stats, char columnSeparator, char decimalSeparator)
        {
            StringBuilder sb = new();

            _ = sb.AppendLine(CsvHeader(columnSeparator));

            foreach (TwPingStats s in stats)
            {
                _ = sb.AppendLine(ToCsvLine(s, columnSeparator, decimalSeparator));
            }

            return sb.ToString();
        }


        // Шаблоны понимают два вида вывода: оригинальный twping из perfSONAR
        // (английский) и клиент twping-go (русский). Оба дают одни и те же
        // величины в одном порядке, различаются только подписи, поэтому шаблон
        // — это альтернатива из двух вариантов подписи с общими группами.
        // Без этого замеры twping-go разбирались бы в пустую статистику и
        // не попадали ни в отчёт, ни в графики.

        [GeneratedRegex(@"(?:from|от)\s+\[([^\]]+)\]:(\d+)\s+(?:to|к)\s+\[([^\]]+)\]:(\d+)")]
        private static partial Regex RegExHeader();
        [GeneratedRegex(@"(?:(\d+)\s+sent,\s+(\d+)\s+lost|отправлено\s+(\d+),\s+потеряно\s+(\d+))\s+\(([\d\.]+)%\)")]
        private static partial Regex RegExSendLoss();
        [GeneratedRegex(@"(?:reflect time min/median/max|время от отражателя мин/медиана/макс) = ([\-\d\.eE\+]+)/([\-\d\.eE\+]+)/([\-\d\.eE\+]+)")]
        private static partial Regex RegExDateTime();
        [GeneratedRegex(@"(?:reflector processing time min/max|время обработки на отражателе мин/макс) = ([\-\d\.eE\+]+)/([\-\d\.eE\+]+)")]
        private static partial Regex RegExReflector();
        [GeneratedRegex(@"(?:round-trip time min/median/max|время кругового обхода мин/медиана/макс) = ([\-\d\.eE\+]+)/([\-\d\.eE\+]+)/([\-\d\.eE\+]+)")]
        private static partial Regex RegExRtt();
        [GeneratedRegex(@"(?:send time min/median/max|время до отражателя мин/медиана/макс) = ([\-\d\.eE\+]+)/([\-\d\.eE\+]+)/([\-\d\.eE\+]+)")]
        private static partial Regex RegExSendTime();
        [GeneratedRegex(@"(?=--- (?:twping statistics|статистика twping))")]
        private static partial Regex RegExMultiLine();
    }
}
