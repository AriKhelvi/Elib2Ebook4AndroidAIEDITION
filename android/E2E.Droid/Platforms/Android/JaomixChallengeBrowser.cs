using System.Net;
using Elib2Ebook.ExternalServices.Jaomix;

namespace E2E.Droid.Services;

/// <summary>Только ручная CAPTCHA остановленной главы. Не создаёт и не заменяет сохранённые входы.</summary>
public sealed class AndroidJaomixChallengeBrowser : IJaomixChallengeBrowser
{
    public async Task<IReadOnlyList<Cookie>> ResolveAsync(JaomixCaptchaChallenge challenge, IReadOnlyList<Cookie> cookies, CancellationToken ct)
    {
        using var lease = BrowserInteractionGate.Enter();
        var session = new JaomixChallengeSession(challenge.ChapterUri, cookies);
        return await MainThread.InvokeOnMainThreadAsync(async () =>
        {
            ct.ThrowIfCancellationRequested();
            var root = Application.Current?.Windows.FirstOrDefault()?.Page
                ?? throw new InvalidOperationException("Не удалось открыть проверку Jaomix.");
            var manager = global::Android.Webkit.CookieManager.Instance;
            if (session.NeedsSeed(uri => manager.GetCookie(uri.AbsoluteUri)))
            {
                foreach (var cookie in session.SeedCookies)
                {
                    ct.ThrowIfCancellationRequested();
                    var value = cookie.Name + "=" + cookie.Value + "; Path=" + cookie.Path
                        + (cookie.Secure ? "; Secure" : "") + (cookie.HttpOnly ? "; HttpOnly" : "");
                    using var callback = new CookieCallback();
                    manager.SetCookie(session.Origin.AbsoluteUri, value, callback);
                    if (!await callback.Result.WaitAsync(TimeSpan.FromSeconds(5), ct))
                        throw new InvalidOperationException("Браузер не принял сеанс текущей загрузки.");
                }
                manager.Flush();
            }
            ct.ThrowIfCancellationRequested();
            var page = new ChallengePage(session, challenge.UserAgent, root.BackgroundColor);
            using var cancellation = ct.Register(() => MainThread.BeginInvokeOnMainThread(page.Cancel));
            try
            {
                await root.Navigation.PushModalAsync(page);
                return await page.Result;
            }
            finally
            {
                try
                {
                    if (root.Navigation.ModalStack.LastOrDefault() == page) await root.Navigation.PopModalAsync();
                }
                finally { page.Release(); }
            }
        });
    }

    private sealed class CookieCallback : Java.Lang.Object, global::Android.Webkit.IValueCallback
    {
        private readonly TaskCompletionSource<bool> _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<bool> Result => _completion.Task;
        public void OnReceiveValue(Java.Lang.Object value) => _completion.TrySetResult(value?.ToString() == "true");
    }

    private sealed class ChallengePage : ContentPage
    {
        private readonly JaomixChallengeSession _session;
        private readonly WebView _web = new();
        private readonly Label _notice;
        private readonly Button _continue;
        private readonly TaskCompletionSource<IReadOnlyList<Cookie>> _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private ChallengeWebViewClient _client;
        private Uri _loaded;
        public Task<IReadOnlyList<Cookie>> Result => _completion.Task;

        public ChallengePage(JaomixChallengeSession session, string userAgent, Color appSurface)
        {
            _session = session;
            Title = "Проверка Jaomix";
            var systemDark = Application.Current?.RequestedTheme == AppTheme.Dark;
            var surface = appSurface is { Alpha: > 0.99f } ? appSurface : Color.FromArgb(systemDark ? "#111418" : "#F8F9FF");
            var dark = surface.Red * 0.2126 + surface.Green * 0.7152 + surface.Blue * 0.0722 < 0.5;
            var primary = Color.FromArgb(dark ? "#9ECAFF" : "#0061A4");
            BackgroundColor = surface;
            var title = new Label { Text = "Проверка Jaomix", FontSize = 16, FontAttributes = FontAttributes.Bold,
                TextColor = Color.FromArgb(dark ? "#E1E2E8" : "#191C20"), VerticalOptions = LayoutOptions.Center };
            _notice = new Label
            {
                Text = "Решите CAPTCHA на странице. Затем нажмите «Продолжить скачивание». Вход в другой аккаунт в этом окне недоступен.",
                FontSize = 13, TextColor = Color.FromArgb(dark ? "#C3C7CF" : "#43474E")
            };
            var cancel = new Button { Text = "Отмена", BackgroundColor = Colors.Transparent, TextColor = primary,
                FontSize = 14, MinimumHeightRequest = 48, CornerRadius = 24, BorderWidth = 0, Padding = new Thickness(12, 8) };
            cancel.Clicked += (_, _) => Cancel();
            _continue = new Button { Text = "Продолжить скачивание", BackgroundColor = primary,
                TextColor = Color.FromArgb(dark ? "#003258" : "#FFFFFF"), FontSize = 14, MinimumHeightRequest = 48,
                CornerRadius = 24, BorderWidth = 0, Padding = new Thickness(24, 10), Margin = new Thickness(0, 8, 0, 0), IsEnabled = false };
            _continue.Clicked += (_, _) => Complete();
            var header = new Grid { Padding = new Thickness(12, 8),
                ColumnDefinitions = { new() { Width = GridLength.Star }, new() { Width = GridLength.Auto } },
                RowDefinitions = { new() { Height = GridLength.Auto }, new() { Height = GridLength.Auto }, new() { Height = GridLength.Auto } } };
            header.Add(title, 0, 0);
            header.Add(cancel, 1, 0);
            header.Add(_notice, 0, 1);
            Grid.SetColumnSpan(_notice, 2);
            header.Add(_continue, 0, 2);
            Grid.SetColumnSpan(_continue, 2);
            _web.Navigating += Navigating;
            _web.Navigated += Navigated;
            _web.HandlerChanged += (_, _) =>
            {
                if (_web.Handler?.PlatformView is global::Android.Webkit.WebView native
                    && _web.Handler is Microsoft.Maui.Handlers.WebViewHandler handler)
                {
                    native.Settings.AllowFileAccess = false;
                    native.Settings.AllowContentAccess = false;
                    native.Settings.MixedContentMode = global::Android.Webkit.MixedContentHandling.NeverAllow;
                    native.Settings.JavaScriptCanOpenWindowsAutomatically = false;
                    native.Settings.SetSupportMultipleWindows(false);
                    native.Settings.DomStorageEnabled = true;
                    // Clearance может быть привязан к User-Agent. Сохраняем UA того же HTTP-задания.
                    if (!string.IsNullOrWhiteSpace(userAgent) && userAgent.Length <= 1024 && !userAgent.Any(char.IsControl))
                        native.Settings.UserAgentString = userAgent;
                    _client?.Dispose();
                    _client = new ChallengeWebViewClient(handler, _session);
                    native.SetWebViewClient(_client);
                }
            };
            var layout = new Grid { RowDefinitions = { new() { Height = GridLength.Auto }, new() { Height = GridLength.Star } } };
            layout.Add(header, 0, 0);
            layout.Add(_web, 0, 1);
            Content = layout;
            _web.Source = session.ChapterUri.AbsoluteUri;
        }

        private void Navigating(object sender, WebNavigatingEventArgs args)
        {
            _loaded = null;
            _continue.IsEnabled = false;
            if (_completion.Task.IsCompleted || !Uri.TryCreate(args.Url, UriKind.Absolute, out var uri) || !_session.AllowsPage(uri))
            {
                args.Cancel = true;
                _notice.Text = "В этом окне доступна только остановленная глава. Для другого аккаунта отмените загрузку и выберите вход во вкладке «Сайты».";
            }
        }

        private void Navigated(object sender, WebNavigatedEventArgs args)
        {
            if (args.Result == WebNavigationResult.Success && Uri.TryCreate(args.Url, UriKind.Absolute, out var uri) && _session.AllowsPage(uri))
            {
                _loaded = uri;
                _continue.IsEnabled = !_completion.Task.IsCompleted;
            }
            else if (!_completion.Task.IsCompleted) _notice.Text = "Страница проверки не загрузилась. Проверьте сеть или отмените загрузку.";
        }

        private void Complete()
        {
            if (_completion.Task.IsCompleted || _loaded == null
                || _web.Handler?.PlatformView is not global::Android.Webkit.WebView native
                || !Uri.TryCreate(native.Url, UriKind.Absolute, out var current) || !_session.AllowsPage(current)) return;
            try
            {
                var manager = global::Android.Webkit.CookieManager.Instance;
                var result = _session.Complete(current, manager.GetCookie(current.AbsoluteUri), uri => manager.GetCookie(uri.AbsoluteUri));
                _completion.TrySetResult(result);
            }
            catch { _notice.Text = "Сеанс изменился. Отмените загрузку, выберите нужный вход во вкладке «Сайты» и начните заново."; }
        }

        public void Cancel() => _completion.TrySetResult(null);
        protected override bool OnBackButtonPressed() { Cancel(); return true; }
        protected override void OnDisappearing() { base.OnDisappearing(); Cancel(); }
        public void Release()
        {
            _web.Navigating -= Navigating;
            _web.Navigated -= Navigated;
            _web.Handler?.DisconnectHandler();
            _client?.Dispose();
        }
    }

    private sealed class ChallengeWebViewClient(Microsoft.Maui.Handlers.WebViewHandler handler, JaomixChallengeSession session)
        : Microsoft.Maui.Platform.MauiWebViewClient(handler)
    {
        public override global::Android.Webkit.WebResourceResponse ShouldInterceptRequest(
            global::Android.Webkit.WebView view, global::Android.Webkit.IWebResourceRequest request)
        {
            if (!Uri.TryCreate(request?.Url?.ToString(), UriKind.Absolute, out var uri)
                || !(request.IsForMainFrame ? session.AllowsPage(uri) : JaomixChallengeSession.AllowsResource(uri)))
                return new global::Android.Webkit.WebResourceResponse("text/plain", "utf-8", new MemoryStream());
            return base.ShouldInterceptRequest(view, request);
        }
    }
}
