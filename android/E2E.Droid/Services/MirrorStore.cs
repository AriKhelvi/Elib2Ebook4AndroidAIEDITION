using System.Text.Json;
using Elib2Ebook.DomainServices.Configs;

namespace E2E.Droid.Services;

/// <summary>Связи сайтов с зеркалами; пароли, cookies и токены сюда не записываются.</summary>
public sealed class MirrorStore
{
    private const string PreferenceKey = "UserSiteMirrorsV1";
    private readonly IPreferences _preferences;
    private readonly SiteMirrorRegistry _registry;
    public event Action Changed;
    public string LoadWarning { get; private set; }
    public IReadOnlyList<SiteMirrorBinding> Bindings => _registry.Bindings;

    public MirrorStore() : this(Preferences.Default, SiteMirrorRegistry.Shared) { }
    public MirrorStore(IPreferences preferences, SiteMirrorRegistry registry)
    {
        _preferences = preferences;
        _registry = registry;
        try
        {
            var bindings = JsonSerializer.Deserialize<List<SiteMirrorBinding>>(_preferences.Get(PreferenceKey, "[]")) ?? [];
            // Даже неактивное зеркало меняет сайт и выбор аккаунта для прямых ссылок.
            if (bindings.RemoveAll(binding => IsMyNovels(binding?.MirrorOrigin)) > 0)
                LoadWarning = "MyNovels теперь поддерживается отдельно. Старая привязка зеркала отключена. Для входа выберите mynovels.me во вкладке «Сайты».";
            _registry.ReplaceBindings(bindings);
        }
        catch (Exception error) when (error is JsonException or ArgumentException or UriFormatException)
        {
            _registry.ReplaceBindings([]);
            LoadWarning = "Не удалось прочитать настройки зеркал. Проверьте их и добавьте заново; исходная запись сохранена.";
        }
    }

    private static bool IsMyNovels(string url) => CredentialStore.NormalizeHost(url)?.TrimEnd('.') == "mynovels.me";

    public void Save(string canonicalUrl, string mirrorUrl, bool trustCredentials, bool active = true, string editingId = null)
    {
        var canonical = SiteMirrorRoute.Origin(new Uri(canonicalUrl));
        var mirror = ParseMirrorOrigin(mirrorUrl);
        canonical = SiteMirrorRoute.Origin(GetterResolver.CanonicalSite(canonical));
        var builtIn = false;
        try { GetterResolver.CanonicalSite(mirror); builtIn = true; }
        catch (ArgumentException) { }
        if (IsMyNovels(mirror.AbsoluteUri) || (builtIn && _registry.Canonicalize(mirror) == mirror))
            throw new ArgumentException("Этот адрес уже относится к встроенному загрузчику. Используйте его напрямую.");
        var values = Bindings.ToList();
        var editing = editingId == null ? null : values.FirstOrDefault(x => x.Id == editingId)
            ?? throw new ArgumentException("Редактируемое зеркало больше не существует. Выберите его заново.");
        var existing = values.FirstOrDefault(x => SiteMirrorRoute.SameOrigin(mirror, new Uri(x.MirrorOrigin)));
        if (editing != null && existing != null && editing.Id != existing.Id)
            throw new ArgumentException("Этот адрес уже сохранён как другое зеркало. Измените его отдельно или укажите другой адрес.");
        if (editing == null && existing != null && !SiteMirrorRoute.SameOrigin(canonical, new Uri(existing.CanonicalOrigin)))
            throw new ArgumentException("Это зеркало уже привязано к другому сайту.");
        var id = editing?.Id ?? existing?.Id ?? Guid.NewGuid().ToString("N");
        values.RemoveAll(x => x.Id == id);
        if (active) values = values.Select(x => x.CanonicalOrigin == canonical.AbsoluteUri ? x with { Active = false } : x).ToList();
        values.Add(new SiteMirrorBinding(id, canonical.AbsoluteUri, mirror.AbsoluteUri, active, trustCredentials));
        Persist(values);
    }

    public void Select(string id, bool active)
    {
        var selected = Bindings.FirstOrDefault(x => x.Id == id) ?? throw new ArgumentException("Зеркало не найдено.");
        Persist(Bindings.Select(x => x.Id == id ? x with { Active = active }
            : active && x.CanonicalOrigin == selected.CanonicalOrigin ? x with { Active = false } : x).ToArray());
    }

    public void Remove(string id) => Persist(Bindings.Where(x => x.Id != id).ToArray());

    public static Uri ParseMirrorOrigin(string value)
    {
        if (!Uri.TryCreate(value?.Trim(), UriKind.Absolute, out var uri) || uri.Scheme != "https" ||
            !string.IsNullOrEmpty(uri.UserInfo) || uri.AbsolutePath is not ("" or "/") || !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment))
            throw new ArgumentException("Укажите только адрес зеркала HTTPS, без пути к книге, параметров и данных входа.");
        return SiteMirrorRoute.Origin(uri);
    }

    private void Persist(IEnumerable<SiteMirrorBinding> values)
    {
        var snapshot = values.ToArray();
        var validation = new SiteMirrorRegistry();
        validation.ReplaceBindings(snapshot);
        _preferences.Set(PreferenceKey, JsonSerializer.Serialize(snapshot));
        _registry.ReplaceBindings(snapshot);
        LoadWarning = null;
        Changed?.Invoke();
    }
}
