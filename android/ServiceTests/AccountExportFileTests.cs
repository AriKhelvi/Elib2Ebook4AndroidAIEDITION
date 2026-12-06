using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using E2E.Droid.Services;

namespace ServiceTests;

public sealed class AccountExportFileTests
{
    private const string Password = "synthetic-export-password";
    private static readonly Lazy<byte[]> Encrypted = new(() => AccountExportFile.Encrypt(Snapshot(), Password));

    internal static AccountExportSnapshot Snapshot() => new(DateTimeOffset.Parse("2026-11-29T12:00:00Z"),
    [
        new("example.com", "manual", [
            new("manual", "Ручной аккаунт", new("test-login", "synthetic-site-password"), true),
            new("typed", "Сеанс", new(null, null, new("litres", "synthetic-access-token", "synthetic-refresh",
                "device", DateTimeOffset.Parse("2026-12-01T12:00:00Z"), "subject"))) ]),
        new("reader.example", null, [new("web", "Браузер", new(null, null, new("browser-cookie", "{\"scopes\":[\"synthetic-cookie\"]}")))])
    ]);

    [Fact]
    public void RoundTripPreservesAllAccountsSessionsAndInactiveSelection()
    {
        var actual = AccountExportFile.Decrypt(Encrypted.Value, Password);
        Assert.Equal(JsonSerializer.Serialize(Snapshot()), JsonSerializer.Serialize(actual));
        Assert.Null(actual.Sites[1].ActiveAccountId);
        Assert.False(actual.Sites[1].Accounts[0].IsActive);
    }

    [Fact]
    public void RepeatedExportUsesFreshSaltAndNonceAndDoesNotExposePlaintext()
    {
        var second = AccountExportFile.Encrypt(Snapshot(), Password);
        Assert.False(Encrypted.Value.AsSpan(20, 16).SequenceEqual(second.AsSpan(20, 16)));
        Assert.False(Encrypted.Value.AsSpan(36, 12).SequenceEqual(second.AsSpan(36, 12)));
        var visible = Encoding.UTF8.GetString(second);
        foreach (var marker in new[] { Password, "test-login", "synthetic-site-password", "synthetic-access-token", "example.com" })
            Assert.DoesNotContain(marker, visible);
    }

    [Theory]
    [InlineData(20)] // Соль
    [InlineData(36)] // Nonce
    [InlineData(48)] // Тег
    [InlineData(64)] // Шифротекст
    public void AuthenticationRejectsTamperedBytesWithoutReturningData(int offset)
    {
        var file = Encrypted.Value.ToArray(); file[offset] ^= 1;
        var error = Assert.Throws<AccountExportException>(() => AccountExportFile.Decrypt(file, Password));
        Assert.Equal("Не удалось расшифровать входы: неверный пароль или повреждённый файл.", error.Message);
        Assert.Null(error.InnerException);
        Assert.DoesNotContain(Password, error.ToString());
    }

    [Fact]
    public void WrongPasswordHasTheSameSafeAuthenticationError()
    {
        var error = Assert.Throws<AccountExportException>(() => AccountExportFile.Decrypt(Encrypted.Value, "different-synthetic-password"));
        Assert.Equal("Не удалось расшифровать входы: неверный пароль или повреждённый файл.", error.Message);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(8)]
    [InlineData(9)]
    [InlineData(10)]
    [InlineData(11)]
    [InlineData(12)]
    [InlineData(16)]
    public void AlteredFormatOrParametersAreRejectedBeforeDecryption(int offset)
    {
        var file = Encrypted.Value.ToArray(); file[offset] ^= 2;
        Assert.Throws<AccountExportException>(() => AccountExportFile.Decrypt(file, Password));
    }

    [Fact]
    public void UnboundedKdfLengthTruncationAndTrailingBytesAreRejected()
    {
        var file = Encrypted.Value.ToArray();
        BinaryPrimitives.WriteInt32LittleEndian(file.AsSpan(12, 4), int.MaxValue);
        Assert.Throws<AccountExportException>(() => AccountExportFile.Decrypt(file, Password));
        foreach (var bad in new[] { Array.Empty<byte>(), new byte[63], Encrypted.Value[..^1], Encrypted.Value.Concat(new byte[] { 0 }).ToArray(),
                     new byte[AccountExportFile.MaximumFileBytes + 1] })
            Assert.Throws<AccountExportException>(() => AccountExportFile.Decrypt(bad, Password));
    }

    [Fact]
    public void EmptySnapshotInvalidSelectionAndDuplicateIdsAreRejected()
    {
        Assert.Throws<AccountExportException>(() => AccountExportFile.Encrypt(new(DateTimeOffset.UtcNow, []), Password));
        var original = Snapshot();
        var site = original.Sites[0];
        foreach (var badSite in new[] {
            site with { ActiveAccountId = "missing" },
            site with { Accounts = [site.Accounts[0] with { IsActive = false }] },
            site with { Accounts = [site.Accounts[0], site.Accounts[0]] },
            site with { Host = "example.com/path" } })
            Assert.Throws<AccountExportException>(() => AccountExportFile.Encrypt(original with { Sites = [badSite] }, Password));
    }

    [Fact]
    public void FieldHostAccountAndTotalJsonLimitsAreEnforced()
    {
        var original = Snapshot(); var site = original.Sites[0];
        Assert.Throws<AccountExportException>(() => AccountExportFile.Encrypt(original with { Sites = Enumerable.Repeat(site, 257).ToArray() }, Password));
        Assert.Throws<AccountExportException>(() => AccountExportFile.Encrypt(original with { Sites = [site with {
            Accounts = Enumerable.Range(0, 1001).Select(i => new SiteAccount(i.ToString(), "test", new("test", "test"))).ToArray(), ActiveAccountId = null }] }, Password));
        Assert.Throws<AccountExportException>(() => AccountExportFile.Encrypt(original with { Sites = [site with {
            Accounts = [site.Accounts[0] with { Credential = new("test", new string('x', 65537)) }] }] }, Password));
        var escaped = new string('\u0001', 64 * 1024);
        var many = Enumerable.Range(0, 30).Select(i => new SiteAccount(i.ToString(), "test", new("test", escaped))).ToArray();
        Assert.Throws<AccountExportException>(() => AccountExportFile.Encrypt(original with { Sites = [site with { Accounts = many, ActiveAccountId = null }] }, Password));
    }

    [Fact]
    public void FiveCharacterPasswordIsSupportedButEmptyAndExcessiveAreNot()
    {
        var cipher = AccountExportFile.Encrypt(Snapshot(), "test5");
        Assert.Equal(Snapshot().CreatedAtUtc, AccountExportFile.Decrypt(cipher, "test5").CreatedAtUtc);
        foreach (var password in new[] { null, "", new string('x', 257) })
            Assert.Throws<AccountExportException>(() => AccountExportFile.Encrypt(Snapshot(), password));
    }

    [Fact]
    public void PasswordGateUsesSlowDerivedVerifierAndRejectsMismatches()
    {
        var salt = Enumerable.Range(0, 16).Select(i => (byte)i).ToArray();
        var key = Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(Password), salt, 600_000, HashAlgorithmName.SHA256, 32);
        Assert.True(AccountExportPasswordGate.MatchesKey(Password, salt, key));
        Assert.False(AccountExportPasswordGate.MatchesKey("wrong", salt, key));
        Assert.False(AccountExportPasswordGate.MatchesKey(Password, salt[..^1], key));
        Assert.False(AccountExportPasswordGate.IsAllowed(Password));
    }

    [Fact]
    public void RecordDescriptionsNeverExposeAccounts()
    {
        Assert.DoesNotContain("test-login", Snapshot().ToString());
        Assert.DoesNotContain("synthetic-site-password", Snapshot().Sites[0].ToString());
    }
}
