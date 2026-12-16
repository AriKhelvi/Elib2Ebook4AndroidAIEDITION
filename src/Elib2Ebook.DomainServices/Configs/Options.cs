using CommandLine;
using Elib2Ebook.Domain.Book;

namespace Elib2Ebook.DomainServices.Configs;

public class Options
{
    public Options() { }

    public Options(IEnumerable<string> url)
    {
        Url = url;
    }

    [Option('u', "url", Required = true, HelpText = "Ссылка на книгу", Separator = ',')]
    public IEnumerable<string> Url { get; set; }

    [Option('f', "format", Required = true, HelpText = "Формат для сохранения книги. Допустимые значения: epub, fb2, cbz, json", Separator = ',')]
    public IEnumerable<string> Format { get; set; }

    [Option('l', "login", Required = false, HelpText = "Логин от системы")]
    public string Login { get; set; }

    [Option('p', "password", Required = false, HelpText = "Пароль от системы")]
    public string Password { get; set; }

    /// <summary>Вход Litnet через браузер. null при гостевом запуске; отклонённый токен передаётся для однократного обновления.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public Func<string, CancellationToken, Task<BrowserAuthSession>> LitnetSessionProvider { get; set; }

    /// <summary>Снимок выбранного браузерного входа; не включать токен в журналы/настройки.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public SiteAuthSession SiteSession { get; set; }

    [Option("proxy", Required = false, HelpText = "Прокси в формате <host>:<port>")]
    public string Proxy { get; set; }

    [Option("flare", Required = false, HelpText = "Адрес flaresolverr")]
    public string Flare { get; set; }

    [Option('s', "save", Required = false, HelpText = "Директория для сохранения книги")]
    public string SavePath { get; set; }

    [Option('c', "cover", Required = false, HelpText = "Сохранить обложку книги в отдельный файл")]
    public bool Cover { get; set; }

    [Option('t', "timeout", Required = false, HelpText = "Timeout для запросов в секундах", Default = 120)]
    public int Timeout { get; set; }

    /// <summary>Соединение и ожидание заголовков; null сохраняет старый Timeout.</summary>
    [Option("headers-timeout", HelpText = "Соединение и заголовки, секунд")]
    public double? HeadersTimeoutSeconds { get; set; }

    /// <summary>Максимальный простой между чтениями тела, а не длительность всей загрузки.</summary>
    [Option("read-idle-timeout", HelpText = "Простой чтения ответа, секунд")]
    public double? ReadIdleTimeoutSeconds { get; set; }

    [Option('d', "delay", Required = false, HelpText = "Задержка между запросами в секундах", Default = 0)]
    public int Delay { get; set; }

    /// <summary>Режим Android: 1 — без паузы, 2 — 0,6–1,5 с, 3 — 5–10 с, 4 — своя пауза.
    /// null сохраняет значение консольного параметра --delay.</summary>
    public int? DelayMode { get; set; }

    public double CustomDelaySeconds { get; set; } = 1;

    [Option("no-image", Required = false, HelpText = "Не загружать картинки")]
    public bool NoImage { get; set; }

    [Option("simple-epub", HelpText = "Упрощённый EPUB без встроенных шрифтов и заданного цвета текста")]
    public bool SimpleEpub { get; set; }

    /// <summary>Для отдельного поста Boosty: собрать также связанные посты того же автора.</summary>
    [Option("boosty-follow-post-links", HelpText = "Рекурсивно собрать ссылки на посты того же автора Boosty")]
    public bool BoostyFollowPostLinks { get; set; }

    [Option("start", Required = false, HelpText = "Стартовый номер главы")]
    public int? Start { get; set; }

    [Option("end", Required = false, HelpText = "Конечный номер главы")]
    public int? End { get; set; }

    [Option("start-name", Required = false, HelpText = "Стартовое название главы")]
    public string StartName { get; set; }

    [Option("end-name", Required = false, HelpText = "Конечное название главы")]
    public string EndName { get; set; }

    /// <summary>Заполняется загрузчиком при выборе диапазона; в настройки и секретные данные не входит.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public ChapterSelection SelectedChapterRange { get; set; }

    [Option("temp", Required = false, HelpText = "Папка для временного хранения картинок")]
    public string TempPath { get; set; }

    /// <summary>Необязательная постоянная папка текстов глав для повторной загрузки. По умолчанию кэш выключен.</summary>
    public string ChapterCachePath { get; set; }

    /// <summary>Постоянная папка сессий сайтов. null — системная папка данных пользователя, пустая строка — без кэша.</summary>
    public string AuthCachePath { get; set; }

    [Option("save-temp", Required = false, HelpText = "Сохранять временные файлы", Default = false)]
    public bool SaveTemp { get; set; }

    [Option("no-chapters", Required = false, HelpText = "Не загружать главы", Default = false)]
    public bool NoChapters { get; set; }

    /// <summary>Диагностическая проба текстовых глав не должна незаметно скачивать аудиокнигу целиком.</summary>
    public bool AllowAudioDownload { get; set; } = true;

    [Option("additional", Required = false, HelpText = "Сохранить дополнительные файлы", Default = false)]
    public bool Additional { get; set; }

    [Option("additional-types", Required = false, HelpText = "Типы дополнительных файлов. Допустимые значения: books, audio, images", Separator = ',')]
    public IEnumerable<AdditionalTypeEnum> AdditionalTypes { get; set; }

    [Option("book-name-pattern", Required = false, HelpText = "Шаблон имени файла.", Default = "{Author.Name} - {Book.Title}")]
    public string BookNamePattern { get; set; } = "{Author.Name} - {Book.Title}";

    public bool HasAdditionalType(AdditionalTypeEnum type)
        => Additional && (AdditionalTypes == null || !AdditionalTypes.Any() || AdditionalTypes.Contains(type));

    public string ResourcesPath => "Patterns";
}
