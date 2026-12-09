using Elib2Ebook.ExternalServices.Litnet;
using System.Text.Json;

namespace E2E.Droid.Services;

/// <summary>Встроенное окно сайта: адрес OAuth либо явно подтверждённый снимок сеанса, без чтения полей входа.</summary>
public sealed class AndroidLitnetAuthorizationBrowser : ILitnetAuthorizationBrowser, IAccountAuthorizationBrowser
{
    private int _open;
    public Task<Uri> AuthorizeAsync(LitnetAuthorizationRequest request, CancellationToken ct)
        => AuthorizeAsync(new AccountAuthorizationRequest("Вход в Litnet", request.AuthorizationUri,
            new Uri(LitnetOAuth.RedirectUri)), ct);

    public async Task<Uri> AuthorizeAsync(AccountAuthorizationRequest request, CancellationToken ct)
        => (await OpenAsync(request, null, ct)).Callback;

    public async Task<string> CaptureSessionAsync(BrowserSessionRequest request, CancellationToken ct)
        => (await OpenAsync(new(request.Title, request.Origin, null), request, ct)).Session;

    private sealed record BrowserResult(Uri Callback, string Session)
    { public override string ToString() => "BrowserResult { данные входа скрыты }"; }

    private async Task<BrowserResult> OpenAsync(AccountAuthorizationRequest request, BrowserSessionRequest capture, CancellationToken ct)
    {
        if (Interlocked.CompareExchange(ref _open, 1, 0) != 0)
            throw new InvalidOperationException("Окно входа уже открыто. Завершите или отмените текущий вход.");
        try
        {
            using var browserLease = BrowserInteractionGate.Enter();
            return await OpenWindowAsync(request, capture, ct);
        }
        finally { Interlocked.Exchange(ref _open, 0); }
    }

    private Task<BrowserResult> OpenWindowAsync(AccountAuthorizationRequest request, BrowserSessionRequest capture, CancellationToken ct)
        => MainThread.InvokeOnMainThreadAsync(async () =>
        {
            ct.ThrowIfCancellationRequested();
            var root = Application.Current?.Windows.FirstOrDefault()?.Page
                ?? throw new InvalidOperationException("Не удалось открыть окно входа.");
            var page = new LitnetLoginPage(request, capture, root.BackgroundColor);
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
                    if (root.Navigation.ModalStack.LastOrDefault() == page)
                        await root.Navigation.PopModalAsync();
                }
                finally { page.ReleaseWebView(); }
            }
        });

    private sealed class LitnetLoginPage : ContentPage
    {
        private readonly AccountAuthorizationRequest _request;
        private readonly TaskCompletionSource<BrowserResult> _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly BrowserSessionRequest _capture;
        private readonly BrowserAuthorizationConfirmation _confirmation;
        private readonly BrowserSessionCapture _sessionCapture;
        private CapturingWebViewClient _capturingClient;
        private Uri _currentUri;
        private long _navigationGeneration;
        private readonly WebView _web;
        private readonly Label _host;
        private readonly Label _notice;
        private bool _capturing;

        public Task<BrowserResult> Result => _completion.Task;

        public LitnetLoginPage(AccountAuthorizationRequest request, BrowserSessionRequest capture, Color appSurface)
        {
            _request = request;
            _capture = capture;
            if (capture?.Source == BrowserSessionSource.Universal)
                _sessionCapture = new(capture.Origin, capture.PageOrigins);
            _confirmation = new(request.CallbackUri);
            Title = request.Title;
            var systemDark = Application.Current?.RequestedTheme == AppTheme.Dark;
            var surface = appSurface is { Alpha: > 0.99f } ? appSurface : Color.FromArgb(systemDark ? "#111418" : "#F8F9FF");
            var dark = surface.Red * 0.2126 + surface.Green * 0.7152 + surface.Blue * 0.0722 < 0.5;
            var primary = Color.FromArgb(dark ? "#9ECAFF" : "#0061A4");
            var onPrimary = Color.FromArgb(dark ? "#003258" : "#FFFFFF");
            BackgroundColor = surface;
            _host = new Label
            {
                Text = request.AuthorizationUri.GetLeftPart(UriPartial.Authority),
                TextColor = Color.FromArgb(dark ? "#E1E2E8" : "#191C20"), FontSize = 16,
                FontAttributes = FontAttributes.Bold, LineBreakMode = LineBreakMode.TailTruncation, MaxLines = 1,
                VerticalOptions = LayoutOptions.Center
            };
            _notice = new Label { Text = capture == null
                ? "Войдите на сайте и завершите его подтверждения. Затем нажмите «Перехватить токен»."
                : "Войдите на сайте, вернитесь на его страницу и нажмите «Перехватить токен». Для другого аккаунта сначала выйдите из прежнего на сайте.",
                TextColor = Color.FromArgb(dark ? "#C3C7CF" : "#43474E"), FontSize = 13 };
            var cancel = new Button
            {
                Text = "Отмена", BackgroundColor = Colors.Transparent, TextColor = primary,
                FontSize = 14, MinimumHeightRequest = 48, CornerRadius = 24, BorderWidth = 0,
                Padding = new Thickness(12, 8)
            };
            cancel.Clicked += (_, _) => Cancel();
            var header = new Grid
            {
                Padding = new Thickness(12, 8),
                BackgroundColor = surface,
                ColumnDefinitions = { new ColumnDefinition { Width = GridLength.Star }, new ColumnDefinition { Width = GridLength.Auto } },
                RowDefinitions = { new RowDefinition { Height = GridLength.Auto }, new RowDefinition { Height = GridLength.Auto }, new RowDefinition { Height = GridLength.Auto } }
            };
            header.Add(_host, 0, 0);
            header.Add(cancel, 1, 0);
            header.Add(_notice, 0, 1);
            Grid.SetColumnSpan(_notice, 2);
            var complete = new Button
            {
                Text = "Перехватить токен", BackgroundColor = primary, TextColor = onPrimary,
                FontSize = 14, MinimumHeightRequest = 48, CornerRadius = 24, BorderWidth = 0,
                Padding = new Thickness(24, 10), Margin = new Thickness(0, 8, 0, 0)
            };
            complete.Clicked += async (_, _) =>
            {
                if (_capturing || _completion.Task.IsCompleted) return;
                _capturing = true;
                complete.IsEnabled = false;
                try { await CaptureAsync(); }
                catch { _notice.Text = "Не удалось прочитать сеанс. Завершите вход на сайте и повторите попытку."; }
                finally { _capturing = false; complete.IsEnabled = !_completion.Task.IsCompleted; }
            };
            header.Add(complete, 0, 2);
            Grid.SetColumnSpan(complete, 2);
            _web = new WebView();
            _web.Navigating += OnNavigating;
            _web.Navigated += OnNavigated;
            _web.HandlerChanged += (_, _) =>
            {
                if (_web.Handler?.PlatformView is global::Android.Webkit.WebView native)
                {
                    native.Settings.AllowFileAccess = false;
                    native.Settings.AllowContentAccess = false;
                    native.Settings.MixedContentMode = global::Android.Webkit.MixedContentHandling.NeverAllow;
                    native.Settings.JavaScriptCanOpenWindowsAutomatically = false;
                    native.Settings.SetSupportMultipleWindows(false);
                    native.Settings.DomStorageEnabled = true;
                    if (_sessionCapture != null && _web.Handler is Microsoft.Maui.Handlers.WebViewHandler handler)
                    {
                        _capturingClient?.Dispose();
                        _capturingClient = new CapturingWebViewClient(handler, _sessionCapture);
                        // Наследуем штатный клиент: Navigating/Navigated, ошибки и синхронизация cookies остаются MAUI.
                        native.SetWebViewClient(_capturingClient);
                    }
                }
            };
            var layout = new Grid
            {
                RowDefinitions = { new RowDefinition { Height = GridLength.Auto }, new RowDefinition { Height = GridLength.Star } }
            };
            layout.Add(header, 0, 0);
            layout.Add(_web, 0, 1);
            Content = layout;
            _web.Source = request.AuthorizationUri.AbsoluteUri;
        }

        private void OnNavigating(object sender, WebNavigatingEventArgs args)
        {
            if (_completion.Task.IsCompleted) { args.Cancel = true; return; }
            _navigationGeneration++;
            _currentUri = null;
            _confirmation.ClearPending();
            if (!Uri.TryCreate(args.Url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps
                || uri.UserInfo.Length != 0)
            {
                _sessionCapture?.BeginNavigation(null);
                args.Cancel = true;
                _notice.Text = "Открываются только защищённые HTTPS-страницы. Используйте вход на сайте.";
                return;
            }
            _sessionCapture?.BeginNavigation(uri);
            _host.Text = "https://" + uri.IdnHost + (uri.IsDefaultPort ? "" : ":" + uri.Port);
            if (_confirmation.ReceiveCallback(uri))
            {
                args.Cancel = true;
                // Не загружаем callback в WebView и не обмениваем код до нажатия пользователем.
                _notice.Text = "Сайт завершил вход. Нажмите «Перехватить токен», чтобы проверить и сохранить сеанс.";
                return;
            }
        }

        private void OnNavigated(object sender, WebNavigatedEventArgs args)
        {
            if (args.Result == WebNavigationResult.Success && Uri.TryCreate(args.Url, UriKind.Absolute, out var uri))
                _currentUri = uri;
            _sessionCapture?.CompleteNavigation(_currentUri, args.Result == WebNavigationResult.Success);
            if (args.Result != WebNavigationResult.Success && !_completion.Task.IsCompleted && !_confirmation.IsReady)
                _notice.Text = "Страница входа не загрузилась. Проверьте подключение и откройте вход заново.";
        }

        private async Task CaptureAsync()
        {
            if (_completion.Task.IsCompleted) return;
            if (_capture == null)
            {
                var callback = _confirmation.Confirm();
                if (callback == null)
                    _notice.Text = "Сайт ещё не завершил вход. Выполните вход и подтверждения на странице, затем нажмите «Перехватить токен».";
                else
                    _completion.TrySetResult(new(callback, null));
                return;
            }
            if (_sessionCapture != null)
            {
                if (_web.Handler?.PlatformView is not global::Android.Webkit.WebView native
                    || !Uri.TryCreate(native.Url, UriKind.Absolute, out var visible)
                    || !_sessionCapture.MatchesPage(visible) || !_sessionCapture.MatchesPage(_currentUri))
                {
                    _notice.Text = $"Вернитесь на {_capture.Origin.IdnHost} после завершения входа.";
                    return;
                }
                try
                {
                    // Native CookieManager видит также HttpOnly. DOM, формы и хранилища IdP не опрашиваются.
                    var snapshot = _sessionCapture.Capture(visible, native.Settings.UserAgentString,
                        origin => global::Android.Webkit.CookieManager.Instance.GetCookie(origin.AbsoluteUri));
                    // Перед фиксацией ещё раз убеждаемся, что вкладка осталась на выбранном сайте.
                    if (_completion.Task.IsCompleted || !Uri.TryCreate(native.Url, UriKind.Absolute, out var latest)
                        || latest != visible || !_sessionCapture.MatchesPage(_currentUri)) return;
                    _completion.TrySetResult(new(null, snapshot.Serialize()));
                }
                catch (InvalidOperationException error) { _notice.Text = error.Message; }
                return;
            }
            if (!_capture.Matches(_currentUri))
            {
                _notice.Text = $"Вернитесь на {_capture?.Origin.IdnHost} после завершения входа.";
                return;
            }
            string session;
            var generation = _navigationGeneration;
            var socialHost = _capture.Mirror?.CanonicalOrigin.IdnHost ?? _capture.Origin.IdnHost;
            if (_capture.Source == BrowserSessionSource.LibSocialToken)
            {
                // Vue завершает callback через router.push без новой загрузки WebView.
                // _currentUri подтверждает загруженный origin, а текущий путь берём из native.Url и JS location.
                if (_web.Handler?.PlatformView is not global::Android.Webkit.WebView socialWeb
                    || !Uri.TryCreate(socialWeb.Url, UriKind.Absolute, out var socialPage)
                    || !LibSocialBrowserSession.CanCapturePage(socialPage, socialHost, _capture.Mirror))
                {
                    _notice.Text = "Завершите вход SocialLIB и вернитесь на страницу выбранного сайта. Затем нажмите «Перехватить токен».";
                    return;
                }
                var raw = await _web.EvaluateJavaScriptAsync(LibSocialBrowserSession.CreateCaptureScript(socialHost, _capture.Mirror));
                session = LibSocialBrowserSession.ParseCaptureResult(raw);
            }
            else if (_capture.Source == BrowserSessionSource.StrokiToken)
            {
                // Известный ключ официального сайта. Пароль и содержимое форм не считываются.
                var raw = await _web.EvaluateJavaScriptAsync("location.origin === 'https://stroki.mts.ru' ? localStorage.getItem('token') : null");
                session = raw?.StartsWith('"') == true ? JsonSerializer.Deserialize<string>(raw) : raw;
                if (session == "null") session = null;
            }
            else
            {
                var cookies = global::Android.Webkit.CookieManager.Instance.GetCookie(_capture.Origin.AbsoluteUri);
                var cookieName = _capture.Source == BrowserSessionSource.BoostyAuthCookie ? "auth=" : "SID=";
                session = _capture.Source == BrowserSessionSource.YandexCookies ? cookies
                    : cookies?.Split(';').Select(part => part.Trim()).Where(part => part.StartsWith(cookieName, StringComparison.Ordinal))
                        .Select(part => part[cookieName.Length..]).SingleOrDefault();
            }
            if (string.IsNullOrWhiteSpace(session) || session.Any(char.IsControl))
            {
                _notice.Text = "Сеанс не найден. Войдите в личный аккаунт на сайте и нажмите кнопку ещё раз.";
                return;
            }
            if (_completion.Task.IsCompleted || generation != _navigationGeneration || !_capture.Matches(_currentUri)
                || _web.Handler?.PlatformView is not global::Android.Webkit.WebView currentWeb
                || !Uri.TryCreate(currentWeb.Url, UriKind.Absolute, out var current) || !_capture.Matches(current)) return;
            if (_capture.Source == BrowserSessionSource.LibSocialToken
                && !LibSocialBrowserSession.CanCapturePage(current, socialHost, _capture.Mirror)) return;
            _completion.TrySetResult(new(null, session));
        }

        public void Cancel() { _confirmation.Cancel(); _sessionCapture?.Stop(); _completion.TrySetCanceled(); }
        protected override bool OnBackButtonPressed() { Cancel(); return true; }
        protected override void OnDisappearing() { base.OnDisappearing(); Cancel(); }

        public void ReleaseWebView()
        {
            _sessionCapture?.Stop();
            _web.Navigating -= OnNavigating;
            _web.Navigated -= OnNavigated;
            _web.Handler?.DisconnectHandler();
            _capturingClient?.Dispose();
            _capturingClient = null;
        }
    }

    /// <summary>Наблюдение без подмены сетевых ответов; callback Android выполняется не на UI-потоке.</summary>
    private sealed class CapturingWebViewClient(Microsoft.Maui.Handlers.WebViewHandler handler, BrowserSessionCapture capture)
        : Microsoft.Maui.Platform.MauiWebViewClient(handler)
    {
        public override global::Android.Webkit.WebResourceResponse ShouldInterceptRequest(
            global::Android.Webkit.WebView view, global::Android.Webkit.IWebResourceRequest request)
        {
            try
            {
                if (Uri.TryCreate(request?.Url?.ToString(), UriKind.Absolute, out var uri))
                    capture.Observe(uri, request.RequestHeaders);
            }
            catch { /* Наблюдение не должно прерывать вход и печатать секретные заголовки в журнал. */ }
            return base.ShouldInterceptRequest(view, request);
        }
    }
}
