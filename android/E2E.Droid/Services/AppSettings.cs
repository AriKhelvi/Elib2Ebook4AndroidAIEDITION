// ============================================================================
// E2E для Android — настройки приложения (хранятся в Android Preferences)
// ----------------------------------------------------------------------------
// [AI-EDITION] Сгенерировано ИИ (Claude, Anthropic) под присмотром человека. Стабильность не гарантируется — см. android/README.md.
// ============================================================================

namespace E2E.Droid.Services;

/// <summary>Настройки приложения (Preferences). Для всех сайтов по умолчанию включена стандартная задержка.</summary>
public sealed class AppSettings
{
    public const string DefaultBookNamePattern = "{Author.Name} - {Book.Title}";
    private const string AdditionalTypesMigrationKey = "AdditionalTypesAudioImagesV1";
    private static readonly object AdditionalTypesMigrationSync = new();
    private static readonly string[] AvailableAdditionalTypes = ["audio", "images"];

    /// <summary>Android SharedPreferences через MAUI Essentials: простые значения, переживают перезапуск.</summary>
    private static IPreferences P => Preferences.Default;

    /// <summary>Любая настройка изменилась (интерфейс может перерисоваться).</summary>
    public event Action Changed;

    public bool BrowserBookUsed
    {
        get => P.Get(nameof(BrowserBookUsed), false);
        set => Set(nameof(BrowserBookUsed), value);
    }

    /// <summary>Последние выбранные форматы (--format): epub, fb2, cbz, txt. Запоминаются автоматически.</summary>
    public IReadOnlyList<string> Formats
    {
        get => Split(P.Get(nameof(Formats), "epub"));
        set => Set(nameof(Formats), string.Join(',', value));
    }

    /// <summary>
    /// Текстовый формат по умолчанию (epub, fb2, txt) — для книг и ранобэ. Манга и комиксы распознаются по сайту
    /// и получают CBZ (см. FormatSupport.ForUrl). Если настройку ещё не задавали — берётся прежний выбор
    /// с главного экрана (ключ Formats), когда он был текстовым.
    /// </summary>
    public string TextFormat
    {
        get
        {
            var value = P.Get(nameof(TextFormat), string.Empty);
            if (FormatSupport.TextFormats.Contains(value))
            {
                return value;
            }

            return Formats.FirstOrDefault(FormatSupport.TextFormats.Contains) ?? "epub";
        }
        set => Set(nameof(TextFormat), FormatSupport.TextFormats.Contains(value) ? value : "epub");
    }

    /// <summary>Таймаут одного запроса в секундах (--timeout, по умолчанию 120).</summary>
    public int Timeout
    {
        get => Math.Clamp(P.Get(nameof(Timeout), 120), 5, 3600);
        set
        {
            var seconds = Math.Clamp(value, 5, 3600);
            var mode = TimeoutPreset(seconds);
            var custom = mode == 4 ? seconds : CustomTimeoutSeconds;
            P.Set(nameof(TimeoutMode), mode);
            P.Set(nameof(CustomTimeoutSeconds), custom);
            Set(nameof(Timeout), seconds);
        }
    }

    /// <summary>60, 120, 240 секунд или своё значение. Старый Timeout определяет режим без сброса.</summary>
    public int TimeoutMode
    {
        get => P.Get(nameof(TimeoutMode), 0) == 4 ? 4 : TimeoutPreset(Timeout);
        set
        {
            var mode = Math.Clamp(value, 1, 4);
            // При первом переключении сохраняем прежний произвольный Timeout отдельно.
            var custom = CustomTimeoutSeconds;
            P.Set(nameof(CustomTimeoutSeconds), custom);
            P.Set(nameof(TimeoutMode), mode);
            Set(nameof(Timeout), mode switch { 1 => 60, 2 => 120, 3 => 240, _ => custom });
        }
    }

    /// <summary>Своя длительность ожидания запроса; сохраняется при переключении на стандартные режимы.</summary>
    public int CustomTimeoutSeconds
    {
        get => Math.Clamp(P.Get(nameof(CustomTimeoutSeconds), Timeout), 5, 3600);
        set
        {
            var seconds = Math.Clamp(value, 5, 3600);
            if (TimeoutMode == 4)
            {
                P.Set(nameof(TimeoutMode), 4);
                P.Set(nameof(Timeout), seconds);
            }
            Set(nameof(CustomTimeoutSeconds), seconds);
        }
    }

    private static int TimeoutPreset(int seconds) => seconds switch { 60 => 1, 120 => 2, 240 => 3, _ => 4 };

    public int HeadersTimeoutSeconds => Timeout;

    /// <summary>До отдельной настройки наследует прежний таймаут пользователя.</summary>
    public int ReadIdleTimeoutSeconds
    {
        get => Math.Clamp(P.Get(nameof(ReadIdleTimeoutSeconds), Timeout), 5, 3600);
        set => Set(nameof(ReadIdleTimeoutSeconds), Math.Clamp(value, 5, 3600));
    }

    /// <summary>Пауза между запросами в секундах (--delay) — для сайтов, которые не любят частые запросы.</summary>
    public int Delay
    {
        get => P.Get(nameof(Delay), 0);
        set => Set(nameof(Delay), Math.Clamp(value, 0, 600));
    }

    /// <summary>Четыре режима паузы: без паузы, стандартная, увеличенная, своя. По умолчанию — второй.</summary>
    public int DelayMode
    {
        get => Math.Clamp(P.Get(nameof(DelayMode), 2), 1, 4);
        set => Set(nameof(DelayMode), Math.Clamp(value, 1, 4));
    }

    /// <summary>Своя пауза, в секундах; используется только в четвёртом режиме.</summary>
    public double CustomDelaySeconds
    {
        get => NormalizeCustomDelay(P.Get(nameof(CustomDelaySeconds), 1d));
        set => Set(nameof(CustomDelaySeconds), NormalizeCustomDelay(value));
    }

    private static double NormalizeCustomDelay(double value) => double.IsFinite(value) ? Math.Clamp(value, 0.01, 120) : 1;

    /// <summary>Прокси (--proxy): http://, https://, socks4:// или socks5://host:port. Пусто — без прокси.</summary>
    public string Proxy
    {
        get => P.Get(nameof(Proxy), string.Empty);
        set => Set(nameof(Proxy), value?.Trim() ?? string.Empty);
    }

    /// <summary>
    /// «Не проверять сертификаты сайтов» — как ядро на ПК. По умолчанию выключено: сертификаты проверяются
    /// (см. CertificatePolicy). Запасной выход для сайтов с неправильным сертификатом.
    /// </summary>
    public bool AllowInsecureTls
    {
        get => P.Get(nameof(AllowInsecureTls), false);
        set => Set(nameof(AllowInsecureTls), value);
    }

    /// <summary>
    /// «Подробный журнал» (Настройки → Отладка): в журнал скачивания добавляются проверки сертификатов, время этапов,
    /// параметры ядра (без пароля) и сохранённые файлы; журнал хранит больше строк.
    /// </summary>
    public bool DebugLog
    {
        get => P.Get(nameof(DebugLog), false);
        set => Set(nameof(DebugLog), value);
    }

    /// <summary>Книга для пробного скачивания в диагностике (качаются 2 главы); пусто — DiagnosticsRunner.DefaultTestUrl.</summary>
    public string DebugTestUrl
    {
        get => P.Get(nameof(DebugTestUrl), string.Empty);
        set => Set(nameof(DebugTestUrl), value?.Trim() ?? string.Empty);
    }

    /// <summary>Шаблон имени файла (--book-name-pattern), например «{Author.Name} - {Book.Title}».</summary>
    public string BookNamePattern
    {
        get => P.Get(nameof(BookNamePattern), DefaultBookNamePattern);
        set => Set(nameof(BookNamePattern), string.IsNullOrWhiteSpace(value) ? DefaultBookNamePattern : value.Trim());
    }

    /// <summary>В EPUB шрифт и цвет текста определяет читалка.</summary>
    public bool SimpleEpub
    {
        get => P.Get(nameof(SimpleEpub), false);
        set => Set(nameof(SimpleEpub), value);
    }

    /// <summary>Иллюстрации в главах. Выключено — как --no-image; встроенная обложка EPUB/FB2 остаётся.</summary>
    public bool Images
    {
        get => P.Get(nameof(Images), true);
        set => Set(nameof(Images), value);
    }

    /// <summary>Только Boosty: объединять связанные посты автора по ссылкам в их тексте.</summary>
    public bool BoostyFollowPostLinks
    {
        get => P.Get(nameof(BoostyFollowPostLinks), false);
        set => Set(nameof(BoostyFollowPostLinks), value);
    }

    /// <summary>Сохранять обложку отдельным файлом рядом с книгой (--cover).</summary>
    public bool Cover
    {
        get => P.Get(nameof(Cover), false);
        set => Set(nameof(Cover), value);
    }

    /// <summary>Сохранять дополнительные аудиофайлы и картинки глав (--additional).</summary>
    public bool Additional
    {
        get
        {
            MigrateAdditionalTypes();
            return P.Get(nameof(Additional), false);
        }
        set
        {
            MigrateAdditionalTypes();
            // Пользователь явно включает дополнения после снятия последнего типа.
            if (value && AdditionalTypes.Count == 0)
                P.Set(nameof(AdditionalTypes), string.Join(',', AvailableAdditionalTypes));
            Set(nameof(Additional), value);
        }
    }

    /// <summary>Явно выбранные audio/images. Пустой набор выключает дополнительные файлы.</summary>
    public IReadOnlyList<string> AdditionalTypes
    {
        get
        {
            MigrateAdditionalTypes();
            return NormalizeAdditionalTypes(Split(P.Get(nameof(AdditionalTypes), string.Empty)));
        }
        set
        {
            MigrateAdditionalTypes();
            var selected = NormalizeAdditionalTypes(value);
            if (selected.Count == 0) P.Set(nameof(Additional), false);
            Set(nameof(AdditionalTypes), string.Join(',', selected));
        }
    }

    private static IReadOnlyList<string> NormalizeAdditionalTypes(IEnumerable<string> types)
        => (types ?? []).Select(type => type?.Trim().ToLowerInvariant())
            .Where(type => AvailableAdditionalTypes.Contains(type)).Distinct().ToArray();

    private static void MigrateAdditionalTypes()
    {
        if (P.Get(AdditionalTypesMigrationKey, false)) return;
        lock (AdditionalTypesMigrationSync)
        {
            if (P.Get(AdditionalTypesMigrationKey, false)) return;
            var previous = Split(P.Get(nameof(AdditionalTypes), string.Empty));
            // Раньше пустой список означал все типы, включая исходные файлы книг.
            var selected = previous.Count == 0 ? AvailableAdditionalTypes : NormalizeAdditionalTypes(previous);
            // Выбор только удалённого типа не должен неожиданно включить аудио и картинки.
            if (selected.Count == 0) P.Set(nameof(Additional), false);
            P.Set(nameof(AdditionalTypes), string.Join(',', selected));
            P.Set(AdditionalTypesMigrationKey, true);
        }
    }

    /// <summary>Начинать скачивание сразу, как только ссылка пришла через «Поделиться».</summary>
    /// <remarks>
    /// В интерфейсе — «Пропустить диалог скачивания» (Да/Нет). Ключ хранения прежний, чтобы выбор не сбросился.
    /// </remarks>
    public bool AutoStartOnShare
    {
        get => P.Get(nameof(AutoStartOnShare), false);
        set => Set(nameof(AutoStartOnShare), value);
    }

    /// <summary>content://-URI папки, выбранной через системный диалог; пусто — Загрузки/Elib2Ebook.</summary>
    public string SaveFolderUri
    {
        get => P.Get(nameof(SaveFolderUri), string.Empty);
        set => Set(nameof(SaveFolderUri), value ?? string.Empty);
    }

    public string SaveFolderName
    {
        get => P.Get(nameof(SaveFolderName), string.Empty);
        set => Set(nameof(SaveFolderName), value ?? string.Empty);
    }

    /// <summary>Папка журналов из «Отладки»; пусто — Загрузки/Elib2Ebook/Logs.</summary>
    public string LogFolderUri
    {
        get => P.Get(nameof(LogFolderUri), string.Empty);
        set => Set(nameof(LogFolderUri), value ?? string.Empty);
    }

    public string LogFolderName
    {
        get => P.Get(nameof(LogFolderName), string.Empty);
        set => Set(nameof(LogFolderName), value ?? string.Empty);
    }

    private void Set<T>(string key, T value)
    {
        P.Set(key, value);
        Changed?.Invoke();
    }

    private static IReadOnlyList<string> Split(string value)
        => value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
}
