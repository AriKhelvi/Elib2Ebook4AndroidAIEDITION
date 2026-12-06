using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace E2E.Droid.Services;

public sealed record AccountExportSite(string Host, string ActiveAccountId, SiteAccount[] Accounts)
{ public override string ToString() => "AccountExportSite { данные входа скрыты }"; }
public sealed record AccountExportSnapshot(DateTimeOffset CreatedAtUtc, AccountExportSite[] Sites)
{ public override string ToString() => "AccountExportSnapshot { данные входа скрыты }"; }
public sealed class AccountExportException(string message) : InvalidOperationException(message);

/// <summary>Пароль открывает только экспорт входов; он не связан с кодом блокировки устройства.</summary>
public static class AccountExportPasswordGate
{
    private const string Salt = "AB9E70B5AA1286934C6C3987BE9E81AC";
    private const string ExpectedKey = "87EA32E01E3C7FF6E30DB1A06CEE8EE8FCAAD61FCFA1226BFC04C0E5D8B57D9A";
    public static bool IsAllowed(string password) => MatchesKey(password, Convert.FromHexString(Salt), Convert.FromHexString(ExpectedKey));

    internal static bool MatchesKey(string password, ReadOnlySpan<byte> salt, ReadOnlySpan<byte> expected)
    {
        if (string.IsNullOrEmpty(password) || password.Length > AccountExportFile.MaximumPasswordCharacters || salt.Length != 16 || expected.Length != 32) return false;
        var bytes = Encoding.UTF8.GetBytes(password);
        Span<byte> digest = stackalloc byte[32];
        try
        {
            Rfc2898DeriveBytes.Pbkdf2(bytes, salt, digest, AccountExportFile.Iterations, HashAlgorithmName.SHA256);
            return CryptographicOperations.FixedTimeEquals(digest, expected);
        }
        finally { CryptographicOperations.ZeroMemory(bytes); CryptographicOperations.ZeroMemory(digest); }
    }
}

/// <summary>Переносимый контейнер .e2eaccounts: AES-256-GCM, PBKDF2-SHA256, без открытого временного файла.</summary>
public static class AccountExportFile
{
    public const int Version = 1;
    public const int Iterations = 600_000;
    public const int MaximumHosts = 256;
    public const int MaximumAccounts = 1000;
    public const int MaximumPlaintextBytes = 8 * 1024 * 1024;
    public const int MaximumPasswordCharacters = 256;
    public const int HeaderLength = 64;
    public const int MaximumFileBytes = MaximumPlaintextBytes + HeaderLength;
    private static ReadOnlySpan<byte> Magic => "E2EACCT\0"u8;
    private const int SaltOffset = 20, SaltLength = 16, NonceOffset = 36, NonceLength = 12, TagOffset = 48, TagLength = 16;
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        MaxDepth = 16
    };

    public static byte[] Encrypt(AccountExportSnapshot snapshot, string password)
    {
        ValidatePassword(password);
        Validate(snapshot);
        byte[] plaintext = null, key = null;
        try
        {
            plaintext = JsonSerializer.SerializeToUtf8Bytes(snapshot, JsonOptions);
            if (plaintext.Length > MaximumPlaintextBytes) throw LimitError();
            var file = new byte[HeaderLength + plaintext.Length];
            Magic.CopyTo(file);
            file[8] = Version;
            file[9] = 1; // PBKDF2-SHA256
            file[10] = 1; // AES-256-GCM
            BinaryPrimitives.WriteInt32LittleEndian(file.AsSpan(12, 4), Iterations);
            BinaryPrimitives.WriteInt32LittleEndian(file.AsSpan(16, 4), plaintext.Length);
            RandomNumberGenerator.Fill(file.AsSpan(SaltOffset, SaltLength));
            RandomNumberGenerator.Fill(file.AsSpan(NonceOffset, NonceLength));
            key = DeriveKey(password, file.AsSpan(SaltOffset, SaltLength));
            using var aes = new AesGcm(key, TagLength);
            aes.Encrypt(file.AsSpan(NonceOffset, NonceLength), plaintext, file.AsSpan(HeaderLength),
                file.AsSpan(TagOffset, TagLength), file.AsSpan(0, TagOffset));
            return file;
        }
        finally
        {
            if (plaintext != null) CryptographicOperations.ZeroMemory(plaintext);
            if (key != null) CryptographicOperations.ZeroMemory(key);
        }
    }

    public static AccountExportSnapshot Decrypt(ReadOnlySpan<byte> file, string password)
    {
        ValidatePassword(password);
        if (file.Length < HeaderLength || file.Length > MaximumFileBytes || !file[..8].SequenceEqual(Magic)) throw InvalidFile();
        if (file[8] != Version) throw new AccountExportException("Эта версия файла входов не поддерживается.");
        if (file[9] != 1 || file[10] != 1 || file[11] != 0 || BinaryPrimitives.ReadInt32LittleEndian(file.Slice(12, 4)) != Iterations)
            throw InvalidFile();
        var length = BinaryPrimitives.ReadInt32LittleEndian(file.Slice(16, 4));
        if (length < 1 || length > MaximumPlaintextBytes || file.Length != HeaderLength + length) throw InvalidFile();
        var plaintext = new byte[length];
        byte[] key = null;
        try
        {
            key = DeriveKey(password, file.Slice(SaltOffset, SaltLength));
            using var aes = new AesGcm(key, TagLength);
            aes.Decrypt(file.Slice(NonceOffset, NonceLength), file[HeaderLength..], file.Slice(TagOffset, TagLength), plaintext, file[..TagOffset]);
            var snapshot = JsonSerializer.Deserialize<AccountExportSnapshot>(plaintext, JsonOptions);
            Validate(snapshot);
            return snapshot;
        }
        catch (CryptographicException) { throw new AccountExportException("Не удалось расшифровать входы: неверный пароль или повреждённый файл."); }
        catch (JsonException) { throw InvalidFile(); }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
            if (key != null) CryptographicOperations.ZeroMemory(key);
        }
    }

    internal static void Validate(AccountExportSnapshot snapshot)
    {
        if (snapshot?.Sites == null) throw InvalidFile();
        if (snapshot.Sites.Length > MaximumHosts) throw LimitError();
        long budget = 1024;
        var totalAccounts = 0;
        var hosts = new HashSet<string>(StringComparer.Ordinal);
        foreach (var site in snapshot.Sites)
        {
            if (site?.Accounts == null || string.IsNullOrWhiteSpace(site.Host) || site.Host.Length > 253 ||
                !Uri.TryCreate("https://" + site.Host + "/", UriKind.Absolute, out var uri) || uri.IdnHost != site.Host ||
                !uri.IsDefaultPort || uri.UserInfo.Length != 0 || uri.AbsolutePath != "/" || !hosts.Add(site.Host)) throw InvalidFile();
            budget += 256;
            AddField(site.Host, 253, ref budget);
            AddField(site.ActiveAccountId, 128, ref budget);
            totalAccounts += site.Accounts.Length;
            if (totalAccounts > MaximumAccounts) throw LimitError();
            var ids = new HashSet<string>(StringComparer.Ordinal);
            foreach (var account in site.Accounts)
            {
                if (account?.Credential == null || string.IsNullOrWhiteSpace(account.Id) || !ids.Add(account.Id) ||
                    account.IsActive != (account.Id == site.ActiveAccountId)) throw InvalidFile();
                budget += 512;
                AddField(account.Id, 128, ref budget);
                AddField(account.Name, 1024, ref budget);
                AddField(account.Credential.Login, 4096, ref budget);
                AddField(account.Credential.Password, 64 * 1024, ref budget);
                if (account.Credential.Session is { } session)
                {
                    AddField(session.Kind, 128, ref budget);
                    AddField(session.AccessToken, 512 * 1024, ref budget);
                    AddField(session.RefreshToken, 64 * 1024, ref budget);
                    AddField(session.DeviceId, 4096, ref budget);
                    AddField(session.Subject, 4096, ref budget);
                }
            }
            if (site.ActiveAccountId != null && !ids.Contains(site.ActiveAccountId)) throw InvalidFile();
        }
        if (totalAccounts == 0) throw new AccountExportException("Нет сохранённых входов для экспорта.");
    }

    private static void AddField(string value, int maxCharacters, ref long budget)
    {
        if (value == null) return;
        if (value.Length > maxCharacters) throw LimitError();
        // Учитываем экранирование JSON до выделения общего буфера с открытыми данными.
        budget += JsonEncodedText.Encode(value).EncodedUtf8Bytes.Length + 16;
        if (budget > MaximumPlaintextBytes) throw LimitError();
    }
    private static byte[] DeriveKey(string password, ReadOnlySpan<byte> salt)
    {
        var bytes = Encoding.UTF8.GetBytes(password);
        try { return Rfc2898DeriveBytes.Pbkdf2(bytes, salt, Iterations, HashAlgorithmName.SHA256, 32); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }
    private static void ValidatePassword(string password)
    {
        if (string.IsNullOrEmpty(password) || password.Length > MaximumPasswordCharacters)
            throw new AccountExportException("Введите пароль экспорта.");
    }
    private static AccountExportException InvalidFile() => new("Файл входов повреждён или имеет неверный формат.");
    private static AccountExportException LimitError() => new("Сохранённых входов слишком много или их данные превышают допустимый размер экспорта.");
}
