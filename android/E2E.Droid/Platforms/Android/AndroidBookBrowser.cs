using System.Net;
using System.Text.Json;
using Elib2Ebook.DomainServices.Configs;
using Elib2Ebook.DomainServices.Misc;
using Web = global::Android.Webkit;

namespace E2E.Droid.Services;

/// <summary>Видимое окно чтения. Не передаёт cookies, не подменяет браузер и не выполняет команды со страницы.</summary>
public sealed class AndroidBookBrowser(AppSettings settings) : IBookBrowser
{
    public Task<IBookWindow> OpenAsync(Uri address, TimeSpan timeout, RequestPacer pacer, CancellationToken ct) =>
        MainThread.InvokeOnMainThreadAsync<IBookWindow>(async () =>
        {
            ct.ThrowIfCancellationRequested();
            var root = Application.Current?.Windows.FirstOrDefault()?.Page
                ?? throw new InvalidOperationException("Не удалось открыть браузер.");
            var lease = BrowserInteractionGate.Enter();
            BookPage page = null;
            try
            {
                page = new BookPage(root.Navigation, address, timeout, pacer, lease);
                await root.Navigation.PushModalAsync(page);
                await page.ConfirmAsync(ct);
                settings.BrowserBookUsed = true;
                return page;
            }
            catch
            {
                if (page != null) await page.DisposeAsync();
                else lease.Dispose();
                throw;
            }
        });

    private sealed class BookPage : ContentPage, IBookWindow
    {
        private readonly INavigation _navigation;
        private readonly IDisposable _lease;
        private readonly TimeSpan _timeout;
        private readonly Uri _start;
        private readonly RequestPacer _pacer;
        private readonly WebView _web = new();
        private readonly Label _location;
        private readonly Label _status;
        private readonly Button _confirm;
        private readonly ProgressBar _progress;
        private readonly CancellationTokenSource _closed = new();
        private readonly TaskCompletionSource<Web.WebView> _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private TaskCompletionSource<bool> _accepted;
        private TaskCompletionSource<bool> _loaded;
        private Uri _expected;
        private bool _reading;
        private bool _disposed;
        private Exception _failure;
        private PageClient _client;
        public CancellationToken Closed => _closed.Token;
        public string Contents { get; private set; }

        public BookPage(INavigation navigation, Uri address, TimeSpan timeout, RequestPacer pacer, IDisposable lease)
        {
            _navigation = navigation;
            _lease = lease;
            _start = _expected = address;
            _timeout = timeout;
            _pacer = pacer;
            var colors = ThemeInterop.Palette;
            BackgroundColor = colors[0];
            var cancel = new Button
            {
                Text = "Отмена", FontSize = 14, TextColor = colors[3], BackgroundColor = Colors.Transparent,
                Padding = new Thickness(12, 6), MinimumHeightRequest = 48, CornerRadius = 24, BorderWidth = 0
            };
            cancel.Clicked += (_, _) => Cancel();
            _confirm = new Button
            {
                Text = "Подтвердить", FontSize = 14, TextColor = colors[4], BackgroundColor = colors[3],
                Padding = new Thickness(16, 6), MinimumHeightRequest = 48, CornerRadius = 24, BorderWidth = 0,
                IsEnabled = false, Opacity = .38, HorizontalOptions = LayoutOptions.End, LineBreakMode = LineBreakMode.WordWrap
            };
            _confirm.PropertyChanged += (_, args) =>
            {
                if (args.PropertyName == nameof(IsEnabled)) _confirm.Opacity = _confirm.IsEnabled ? 1 : .38;
            };
            _confirm.Clicked += (_, _) => { _confirm.IsEnabled = false; _accepted?.TrySetResult(true); };
            _location = new Label
            {
                Text = address.GetLeftPart(UriPartial.Path), LineBreakMode = LineBreakMode.TailTruncation,
                MaxLines = 1, FontSize = 15, FontAttributes = FontAttributes.Bold, TextColor = colors[1]
            };
            _status = new Label { Text = "Открываю страницу…", FontSize = 13, TextColor = colors[2] };
            _progress = new ProgressBar { ProgressColor = colors[3], IsVisible = false };
            var tools = new Grid
            {
                ColumnDefinitions = { new() { Width = GridLength.Auto }, new() { Width = GridLength.Star } },
                ColumnSpacing = 8
            };
            tools.Add(cancel, 0, 0);
            tools.Add(_confirm, 1, 0);
            var header = new VerticalStackLayout
            {
                Padding = new Thickness(16, 6, 16, 10), Spacing = 5,
                Children = { tools, _location, _status, _progress }
            };
            var layout = new Grid { RowDefinitions = { new() { Height = GridLength.Auto }, new() { Height = GridLength.Star } } };
            layout.Add(header, 0, 0);
            layout.Add(_web, 0, 1);
            _web.HandlerChanged += Configure;
            Content = layout;
        }

        private void Configure(object sender, EventArgs e)
        {
            if (_disposed || _web.Handler?.PlatformView is not Web.WebView native ||
                _web.Handler is not Microsoft.Maui.Handlers.WebViewHandler handler) return;
            native.Settings.AllowFileAccess = false;
            native.Settings.AllowContentAccess = false;
            native.Settings.MixedContentMode = Web.MixedContentHandling.NeverAllow;
            native.Settings.JavaScriptCanOpenWindowsAutomatically = false;
            native.Settings.SetSupportMultipleWindows(false);
            native.Settings.DomStorageEnabled = true;
            native.Settings.JavaScriptEnabled = true;
            _client = new PageClient(handler, this);
            native.SetWebViewClient(_client);
            _ready.TrySetResult(native);
        }

        public async Task ConfirmAsync(CancellationToken ct)
        {
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct, Closed);
            try
            {
                await NavigateAsync(_start, stop.Token);
                await WaitForUserAsync("Проверьте оглавление. После подтверждения оставьте браузер открытым.", stop.Token);
                var native = await _ready.Task.WaitAsync(stop.Token);
                if (!BrowserBook.TryAddress(native.Url, out var current) || !BrowserBook.CardHost(_start, current))
                    throw new IncompleteBookException("Откройте оглавление на выбранном сайте.");
                _expected = current;
                _reading = true;
                Contents = await SnapshotAsync(true, stop.Token);
            }
            catch (OperationCanceledException) when (Closed.IsCancellationRequested && !ct.IsCancellationRequested)
            {
                throw new BrowserBookCancelledException();
            }
        }

        private async Task WaitForUserAsync(string message, CancellationToken ct)
        {
            if (_failure != null) throw _failure;
            _status.Text = message;
            _accepted = new(TaskCreationOptions.RunContinuationsAsynchronously);
            _confirm.IsVisible = _confirm.IsEnabled = true;
            await _accepted.Task.WaitAsync(ct);
            _confirm.IsVisible = false;
            if (_failure != null) throw _failure;
        }

        public Task<string> ReadChapterAsync(Uri address, int number, int total, CancellationToken ct) =>
            MainThread.InvokeOnMainThreadAsync(async () =>
            {
                ct.ThrowIfCancellationRequested();
                _status.Text = $"Глава {number} из {total} · Оставьте браузер открытым";
                _progress.IsVisible = true;
                _progress.Progress = (number - 1d) / total;
                await NavigateAsync(address, ct);
                var result = await SnapshotAsync(false, ct);
                _progress.Progress = (double)number / total;
                return result;
            });

        private async Task NavigateAsync(Uri address, CancellationToken ct)
        {
            if (_failure != null) throw _failure;
            var native = await _ready.Task.WaitAsync(_timeout, ct);
            ct.ThrowIfCancellationRequested();
            _loaded = new(TaskCreationOptions.RunContinuationsAsynchronously);
            _expected = address;
            _location.Text = address.GetLeftPart(UriPartial.Path);
            native.LoadUrl(address.AbsoluteUri);
            try { await _loaded.Task.WaitAsync(_timeout, ct); }
            catch (TimeoutException) { throw new TimeoutException("Браузер не дождался загрузки страницы. Проверьте соединение и таймаут."); }
            if (_failure != null) throw _failure;
        }

        private bool Allowed(string url) => BrowserBook.TryAddress(url, out var uri) &&
            (_reading ? BrowserBook.SamePage(_expected, uri) : BrowserBook.CardHost(_start, uri));

        private void Failed(Exception error)
        {
            if (_disposed || _closed.IsCancellationRequested) return;
            _failure ??= error;
            _loaded?.TrySetResult(false);
            _accepted?.TrySetResult(false);
        }

        private async Task<string> SnapshotAsync(bool contents, CancellationToken ct)
        {
            var native = await _ready.Task.WaitAsync(ct);
            var script = contents ? BrowserBookScript.Contents : BrowserBookScript.Chapter;
            var started = System.Diagnostics.Stopwatch.StartNew();
            var resumed = false;
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                if (_failure != null) throw _failure;
                if (!Allowed(native.Url)) throw new IncompleteBookException("Браузер перешёл на другую страницу.");
                var url = native.Url;
                var callback = new ScriptResult();
                native.EvaluateJavascript(script, callback);
                var json = await callback.Result.WaitAsync(_timeout, ct);
                if (_failure != null) throw _failure;
                if (url != native.Url || !Allowed(native.Url) || string.IsNullOrEmpty(json) || json.Length > 3_000_000)
                    throw new IncompleteBookException("Страница изменилась или браузер не смог прочитать текст.");
                using var doc = JsonDocument.Parse(json);
                if (!doc.RootElement.TryGetProperty("url", out var actual) ||
                    !BrowserBook.TryAddress(actual.GetString(), out var observed) ||
                    !BrowserBook.SamePage(new Uri(native.Url), observed))
                    throw new IncompleteBookException("Не удалось подтвердить адрес открытой страницы.");
                if (!doc.RootElement.TryGetProperty("retry", out var retry) || retry.ValueKind != JsonValueKind.True) return json;
                // Повторно читаем только уже открытый DOM. Повторного запроса к сайту нет.
                if (started.Elapsed >= TimeSpan.FromSeconds(Math.Min(8, _timeout.TotalSeconds)))
                {
                    if (resumed) return json;
                    await WaitForUserAsync(contents
                        ? "Оглавление пока не видно. Когда оно появится, нажмите «Подтвердить»."
                        : "Текст пока не виден. Когда он появится, нажмите «Подтвердить». Собранные главы остаются в этом окне.", ct);
                    resumed = true;
                    started.Restart();
                }
                else await Task.Delay(400, ct);
            }
        }

        private void Cancel()
        {
            if (!_disposed) _closed.Cancel();
        }

        protected override bool OnBackButtonPressed() { Cancel(); return true; }
        protected override void OnDisappearing() { base.OnDisappearing(); Cancel(); }

        public ValueTask DisposeAsync() => new(MainThread.InvokeOnMainThreadAsync(async () =>
        {
            if (_disposed) return;
            _disposed = true;
            _closed.Cancel();
            try
            {
                if (_web.Handler?.PlatformView is Web.WebView native) native.StopLoading();
                if (_navigation.ModalStack.LastOrDefault() == this) await _navigation.PopModalAsync();
            }
            finally
            {
                try
                {
                    _web.HandlerChanged -= Configure;
                    _web.Handler?.DisconnectHandler();
                    _client?.Dispose();
                }
                finally
                {
                    _closed.Dispose();
                    _lease.Dispose();
                }
            }
        }));

        private sealed class ScriptResult : Java.Lang.Object, Web.IValueCallback
        {
            private readonly TaskCompletionSource<string> _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
            internal Task<string> Result => _completion.Task;
            public void OnReceiveValue(Java.Lang.Object value)
            {
                try
                {
                    var raw = value?.ToString();
                    _completion.TrySetResult(raw?.StartsWith('"') == true ? JsonSerializer.Deserialize<string>(raw) : null);
                }
                catch (JsonException) { _completion.TrySetResult(null); }
                finally { Dispose(); }
            }
        }

        private sealed class PageClient(Microsoft.Maui.Handlers.WebViewHandler handler, BookPage owner)
            : Microsoft.Maui.Platform.MauiWebViewClient(handler)
        {
            public override bool ShouldOverrideUrlLoading(Web.WebView view, Web.IWebResourceRequest request)
            {
                if (request?.IsForMainFrame != true) return false;
                if (owner.Allowed(request.Url?.ToString())) return false;
                if (owner._reading) owner.Failed(new IncompleteBookException("Сайт перенаправил главу на другую страницу."));
                else owner._status.Text = "В этом окне доступны только страницы выбранного сайта.";
                return true;
            }

            public override void OnPageStarted(Web.WebView view, string url, global::Android.Graphics.Bitmap favicon)
            {
                if (!owner.Allowed(url))
                {
                    view.StopLoading();
                    owner.Failed(new IncompleteBookException("Переход за пределы выбранной страницы остановлен."));
                    return;
                }
                owner._confirm.IsEnabled = false;
                owner._location.Text = new Uri(url).GetLeftPart(UriPartial.Path);
                base.OnPageStarted(view, url, favicon);
            }

            public override void OnPageFinished(Web.WebView view, string url)
            {
                base.OnPageFinished(view, url);
                if (url != view.Url || !owner.Allowed(url) || owner._failure != null) return;
                owner._loaded?.TrySetResult(true);
                if (owner._accepted?.Task.IsCompleted == false) owner._confirm.IsEnabled = true;
            }

            public override void OnReceivedError(Web.WebView view, Web.IWebResourceRequest request, Web.WebResourceError error)
            {
                if (request?.IsForMainFrame == true)
                    owner.Failed(new HttpRequestException("Браузер не смог загрузить страницу. Проверьте адрес и соединение."));
                base.OnReceivedError(view, request, error);
            }

            public override void OnReceivedHttpError(Web.WebView view, Web.IWebResourceRequest request, Web.WebResourceResponse response)
            {
                if (request?.IsForMainFrame != true || response == null) return;
                var status = (HttpStatusCode)response.StatusCode;
                using var reply = new HttpResponseMessage(status);
                foreach (var (name, value) in response.ResponseHeaders ?? new Dictionary<string, string>())
                    if (name.Equals("Retry-After", StringComparison.OrdinalIgnoreCase) || name.Equals("Date", StringComparison.OrdinalIgnoreCase))
                        reply.Headers.TryAddWithoutValidation(name, value);
                try { owner._pacer.ObserveResponse(owner._expected, reply); }
                catch (SiteRequestLimitException ex) { owner.Failed(ex); return; }
                owner.Failed(new HttpRequestException($"Сайт не отдал страницу (HTTP {(int)status}). Сборка остановлена.", null, status));
            }
        }
    }
}
