using System.Reflection;
using Elib2Ebook.Domain.Book;
using Elib2Ebook.DomainServices.Configs;
using Elib2Ebook.DomainServices.Getters;
using E2E.Droid.Services;

namespace ServiceTests;

public sealed class MirrorStoreTests
{
    [Fact]
    public async Task PublicTitleWithoutMirrorResponseDoesNotClaimCompatibility()
    {
        using var fixture = RateLimitFixture.Use();
        var result = await new MirrorProbeService().CheckAsync(RateLimitFixture.Site, "https://custom.example",
            RateLimitFixture.Site + "/book/1", CancellationToken.None);
        Assert.False(result.Success);
        Assert.Contains("не подтверждена", result.Message);
    }

    [Fact]
    public async Task CancelledCompatibilityProbeDoesNotStartGetter()
    {
        using var fixture = RateLimitFixture.Use();
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(() => new MirrorProbeService().CheckAsync(
            RateLimitFixture.Site, "https://custom.example", RateLimitFixture.Site + "/book/1", cancellation.Token));
        Assert.Empty(RateLimitFixture.Requests);
    }

    [Fact]
    public void BindingsPersistWithOneActiveMirrorAndAnonymousDefault()
    {
        using var fixture = RateLimitFixture.Use();
        var preferences = new RateLimitFixture.Preferences();
        var registry = new SiteMirrorRegistry();
        var store = new MirrorStore(preferences, registry);
        store.Save(RateLimitFixture.Site, "https://first-custom.example", false);
        store.Save(RateLimitFixture.Site, "https://second-custom.example", true);
        var saved = new MirrorStore(preferences, registry);
        Assert.Equal(2, saved.Bindings.Count);
        var active = Assert.Single(saved.Bindings, x => x.Active);
        Assert.Equal("https://second-custom.example/", active.MirrorOrigin);
        Assert.True(active.TrustCredentials);
        var first = saved.Bindings.Single(x => !x.Active);
        Assert.False(first.TrustCredentials);
        saved.Select(first.Id, true);
        Assert.Equal(first.Id, Assert.Single(saved.Bindings, x => x.Active).Id);
        saved.Remove(first.Id);
        Assert.Null(registry.Resolve(new Uri(RateLimitFixture.Site)));
    }

    [Fact]
    public void BadStoredBindingsDoNotActivateAndPreserveOriginalForRecovery()
    {
        var preferences = new RateLimitFixture.Preferences();
        preferences.Set("UserSiteMirrorsV1", "{broken}");
        var store = new MirrorStore(preferences, new SiteMirrorRegistry());
        Assert.Empty(store.Bindings);
        Assert.NotNull(store.LoadWarning);
        Assert.Equal("{broken}", preferences.Get("UserSiteMirrorsV1", ""));
    }

    [Theory]
    [InlineData("https://mynovels.me/", true)]
    [InlineData("https://WWW.MyNovels.me/", false)]
    [InlineData("https://mynovels.me./", true)]
    public void OldMyNovelsMirrorCannotRedirectBooksOrCredentials(string origin, bool active)
    {
        var preferences = new RateLimitFixture.Preferences();
        var registry = new SiteMirrorRegistry();
        var legacy = new SiteMirrorBinding("old", "https://tl.rulate.ru/", origin, active, true);
        var other = new SiteMirrorBinding("keep", "https://legacy-catalog.example/", "https://mynovels.me.example/", true);
        var original = System.Text.Json.JsonSerializer.Serialize(new[] { legacy, other });
        preferences.Set("UserSiteMirrorsV1", original);

        var store = new MirrorStore(preferences, registry);

        var book = new Uri(origin + "book/9");
        Assert.Equal(book, registry.Canonicalize(book));
        Assert.Null(registry.Resolve(book));
        Assert.Null(registry.Resolve(new Uri(legacy.CanonicalOrigin)));
        Assert.Equal(other, Assert.Single(store.Bindings));
        Assert.Contains("mynovels.me", store.LoadWarning);
        Assert.Equal(original, preferences.Get("UserSiteMirrorsV1", ""));
    }

    [Fact]
    public void MyNovelsWithWwwCannotBeAddedBackAsMirror()
    {
        using var fixture = RateLimitFixture.Use();
        var store = new MirrorStore(new RateLimitFixture.Preferences(), new SiteMirrorRegistry());
        Assert.Throws<ArgumentException>(() => store.Save(RateLimitFixture.Site, "https://www.mynovels.me", true));
        Assert.Empty(store.Bindings);
    }

    [Fact]
    public void EditingReplacesOldOriginWithSameIdentityAndOneNotification()
    {
        using var fixture = RateLimitFixture.Use();
        var preferences = new RateLimitFixture.Preferences();
        var registry = new SiteMirrorRegistry();
        var store = new MirrorStore(preferences, registry);
        store.Save(RateLimitFixture.Site, "https://old-custom.example", true);
        var old = Assert.Single(store.Bindings);
        var changed = 0;
        store.Changed += () => changed++;

        store.Save(RateLimitFixture.Site, "https://new-custom.example", false, editingId: old.Id);

        var updated = Assert.Single(store.Bindings);
        Assert.Equal(old.Id, updated.Id);
        Assert.Equal("https://new-custom.example/", updated.MirrorOrigin);
        Assert.True(updated.Active);
        Assert.False(updated.TrustCredentials);
        Assert.Equal(new Uri("https://old-custom.example/book/1"), registry.Canonicalize(new Uri("https://old-custom.example/book/1")));
        Assert.Equal("new-custom.example", registry.Resolve(new Uri(RateLimitFixture.Site)).MirrorOrigin.Host);
        Assert.Equal(1, changed);
        Assert.Equal(updated, Assert.Single(new MirrorStore(preferences, new SiteMirrorRegistry()).Bindings));
    }

    [Fact]
    public void EditingCanMoveToDifferentSiteWithoutLeavingOldRecord()
    {
        using var fixture = RateLimitFixture.Use();
        var store = new MirrorStore(new RateLimitFixture.Preferences(), new SiteMirrorRegistry());
        store.Save(RateLimitFixture.Site, "https://first-custom.example", false);
        var first = Assert.Single(store.Bindings);
        store.Save(RateLimitFixture.Other, "https://other-custom.example", false);
        var other = store.Bindings.Single(x => x.Id != first.Id);

        store.Save(RateLimitFixture.Other, first.MirrorOrigin, true, editingId: first.Id);

        Assert.Equal(2, store.Bindings.Count);
        var updated = store.Bindings.Single(x => x.Id == first.Id);
        Assert.Equal(new Uri(RateLimitFixture.Other), new Uri(updated.CanonicalOrigin));
        Assert.Equal(first.MirrorOrigin, updated.MirrorOrigin);
        Assert.True(updated.TrustCredentials);
        Assert.True(updated.Active);
        Assert.False(store.Bindings.Single(x => x.Id == other.Id).Active);
        Assert.DoesNotContain(store.Bindings, x => x.CanonicalOrigin == first.CanonicalOrigin);
    }

    [Theory]
    [InlineData("missing-id")]
    [InlineData("")]
    public void UnknownEditingIdentityCannotCreateOrActivateMirror(string editingId)
    {
        using var fixture = RateLimitFixture.Use();
        var preferences = new RateLimitFixture.Preferences();
        var store = new MirrorStore(preferences, new SiteMirrorRegistry());
        store.Save(RateLimitFixture.Site, "https://old-custom.example", false);
        var before = store.Bindings.ToArray();
        var persisted = preferences.Get("UserSiteMirrorsV1", "");
        var changed = 0;
        store.Changed += () => changed++;

        Assert.Throws<ArgumentException>(() => store.Save(RateLimitFixture.Site, "https://new-custom.example", true, editingId: editingId));

        Assert.Equal(before, store.Bindings);
        Assert.Equal(persisted, preferences.Get("UserSiteMirrorsV1", ""));
        Assert.Equal(0, changed);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void EditingCannotOverwriteAnotherMirrorsOriginEvenOnSameSite(bool otherSite)
    {
        using var fixture = RateLimitFixture.Use();
        var preferences = new RateLimitFixture.Preferences();
        var store = new MirrorStore(preferences, new SiteMirrorRegistry());
        store.Save(RateLimitFixture.Site, "https://first-custom.example", false);
        var first = Assert.Single(store.Bindings);
        store.Save(otherSite ? RateLimitFixture.Other : RateLimitFixture.Site, "https://second-custom.example", false);
        var before = store.Bindings.ToArray();
        var persisted = preferences.Get("UserSiteMirrorsV1", "");
        var changed = 0;
        store.Changed += () => changed++;

        Assert.Throws<ArgumentException>(() => store.Save(RateLimitFixture.Site, "https://second-custom.example", true, editingId: first.Id));

        Assert.Equal(before, store.Bindings);
        Assert.Equal(persisted, preferences.Get("UserSiteMirrorsV1", ""));
        Assert.Equal(0, changed);
    }

    [Fact]
    public void SaveWithoutEditingIdentityStillUpdatesSameOriginAndCanLeaveItInactive()
    {
        using var fixture = RateLimitFixture.Use();
        var store = new MirrorStore(new RateLimitFixture.Preferences(), new SiteMirrorRegistry());
        store.Save(RateLimitFixture.Site, "https://first-custom.example", false);
        var id = Assert.Single(store.Bindings).Id;

        store.Save(RateLimitFixture.Site, "https://first-custom.example", true, active: false);

        var updated = Assert.Single(store.Bindings);
        Assert.Equal(id, updated.Id);
        Assert.True(updated.TrustCredentials);
        Assert.False(updated.Active);
    }

    [Theory]
    [InlineData("http://new.example")]
    [InlineData("https://user:secret@new.example")]
    [InlineData("https://new.example/books/123")]
    [InlineData("https://new.example?token=private")]
    public void BadMirrorInputIsRejected(string mirror)
    {
        using var fixture = RateLimitFixture.Use();
        var store = new MirrorStore(new RateLimitFixture.Preferences(), new SiteMirrorRegistry());
        Assert.Throws<ArgumentException>(() => store.Save(RateLimitFixture.Site, mirror, false));
        Assert.Empty(store.Bindings);
    }

    [Fact]
    public void ExistingBuiltInSiteCannotBeHijackedAsDifferentSitesMirror()
    {
        using var fixture = RateLimitFixture.Use();
        var store = new MirrorStore(new RateLimitFixture.Preferences(), new SiteMirrorRegistry());
        Assert.Throws<ArgumentException>(() => store.Save(RateLimitFixture.Site, RateLimitFixture.Other, true));
        Assert.Empty(store.Bindings);
    }

    [Fact]
    public void RootRegistrationSupportsPathSpecificSitesAndPreservesComicAndAudioFormats()
    {
        using var fixture = new PathSpecificFixture();
        var oldBindings = SiteMirrorRegistry.Shared.Bindings;
        try
        {
            var store = new MirrorStore(new RateLimitFixture.Preferences(), SiteMirrorRegistry.Shared);
            Assert.False(GetterResolver.IsSupported(new Uri("https://books.yandex.ru")));
            store.Save("https://books.yandex.ru", "https://books-mirror.example", false);
            Assert.True(GetterResolver.IsSupported(new Uri("https://books-mirror.example/comicbooks/test")));
            Assert.Equal("books.yandex.ru", GetterResolver.CanonicalSite(new Uri("https://books-mirror.example/comicbooks/test")).Host);
            Assert.Equal("cbz", FormatSupport.ForUrl("https://books-mirror.example/comicbooks/test", "fb2"));
            Assert.Equal("audio-zip", FormatSupport.ForUrl("https://books-mirror.example/audiobooks/test", "fb2"));
            Assert.Equal("fb2", FormatSupport.ForUrl("https://books-mirror.example/books/test", "fb2"));
            Assert.False(GetterResolver.ResolveMirror(new Uri("https://books.yandex.ru/comicbooks/test")).TrustCredentials);
        }
        finally { SiteMirrorRegistry.Shared.ReplaceBindings(oldBindings); }
    }

    [Fact]
    public void CustomLinkAndBuiltInMirrorShareCanonicalSiteAndSnapshot()
    {
        using var fixture = RateLimitFixture.Use();
        var oldBindings = SiteMirrorRegistry.Shared.Bindings;
        try
        {
            var store = new MirrorStore(new RateLimitFixture.Preferences(), SiteMirrorRegistry.Shared);
            store.Save(RateLimitFixture.Site, "https://custom.example", false);
            var original = new Uri(RateLimitFixture.Mirror + "/book/1");
            var frozen = GetterResolver.ResolveMirror(original);
            Assert.Equal(new Uri(RateLimitFixture.Site + "/book/1"), frozen.Canonicalize(original));
            Assert.Equal("rate-limit.example.test", GetterResolver.SiteHost(new Uri("https://custom.example/book/1")));
            store.Remove(Assert.Single(store.Bindings).Id);
            Assert.False(GetterResolver.IsSupported(new Uri("https://custom.example/book/1")));
            Assert.Equal(new Uri("https://custom.example/book/1"), frozen.Rewrite(frozen.Canonicalize(original)));
        }
        finally { SiteMirrorRegistry.Shared.ReplaceBindings(oldBindings); }
    }

    private sealed class PathSpecificFixture : IDisposable
    {
        private readonly FieldInfo _types = typeof(GetterResolver).GetField("_getterTypes", BindingFlags.NonPublic | BindingFlags.Static)!;
        private readonly FieldInfo _probes = typeof(GetterResolver).GetField("_probes", BindingFlags.NonPublic | BindingFlags.Static)!;
        private readonly object _oldTypes;
        private readonly object _oldProbes;
        public PathSpecificFixture()
        {
            _oldTypes = _types.GetValue(null);
            _oldProbes = _probes.GetValue(null);
            _types.SetValue(null, new[] { typeof(MirrorPathSpecificGetter) });
            _probes.SetValue(null, null);
        }
        public void Dispose() { _types.SetValue(null, _oldTypes); _probes.SetValue(null, _oldProbes); }
    }
}

public sealed class MirrorPathSpecificGetter(BookGetterConfig config) : GetterBase(config)
{
    protected override Uri SystemUrl => new("https://books.yandex.ru");
    public override bool IsSameUrl(Uri url) => url.Host == SystemUrl.Host &&
        url.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() is "books" or "audiobooks" or "comicbooks";
    public override Task<Book> Get(Uri url) => throw new InvalidOperationException("Тест распознавания не должен обращаться за книгой.");
}
