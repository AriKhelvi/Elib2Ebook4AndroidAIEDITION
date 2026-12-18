/* E2E для Android — тема, скрытие нижней панели при открытой клавиатуре, мелкие помощники
   [AI-EDITION] Сгенерировано ИИ (Claude, Anthropic) под присмотром человека. Стабильность не гарантируется — см. android/README.md.

   Темы: system (как в системе) | light | dark | amoled | eink. Выбор хранится в localStorage
   (ключ тот же, что раньше, — старые значения light/dark подхватываются), на <html> ставится
   data-theme с итоговой темой — по нему css/m3.css выбирает цвета. */
(function () {
    const THEME_KEY = 'elib-theme';
    const DYNAMIC_KEY = 'elib-dynamic';   // '0' — цвета из обоев выключены
    const PALETTE_KEY = 'elib-palette';   // {light:{--md-…:#…}, dark:{…}} — палитра Material You от Android
    const MODES = ['system', 'light', 'dark', 'amoled', 'eink'];
    const DARK_THEMES = ['dark', 'amoled'];
    // В AMOLED из палитры берутся только акценты — фон остаётся чисто чёрным
    const AMOLED_KEYS = ['--md-primary', '--md-on-primary', '--md-primary-container', '--md-on-primary-container',
        '--md-secondary-container', '--md-on-secondary-container', '--md-tertiary-container',
        '--md-on-tertiary-container', '--md-inverse-primary'];
    const systemDark = window.matchMedia('(prefers-color-scheme: dark)');
    let appliedKeys = [];
    let refreshingPalette = false;

    function read(key) {
        try { return localStorage.getItem(key); } catch (e) { return null; }
    }

    function write(key, value) {
        try {
            if (value === null) localStorage.removeItem(key);
            else localStorage.setItem(key, value);
        } catch (e) { }
    }

    function savedMode() {
        const value = read(THEME_KEY);
        return MODES.indexOf(value) > 0 ? value : 'system';
    }

    function effective(mode) {
        return mode === 'system' ? (systemDark.matches ? 'dark' : 'light') : mode;
    }

    function dynamicEnabled() {
        return read(DYNAMIC_KEY) !== '0';
    }

    function palette() {
        try { return JSON.parse(read(PALETTE_KEY) || 'null'); } catch (e) { return null; }
    }

    // Цвета из обоев — inline-переменными на <html>: они перекрывают фиксированную палитру из m3.css
    function applyPalette(theme) {
        const style = document.documentElement.style;
        appliedKeys.forEach(key => style.removeProperty(key));
        appliedKeys = [];

        const p = palette();
        if (!dynamicEnabled() || !p || theme === 'eink') return;
        const scheme = theme === 'light' ? p.light : p.dark;
        if (!scheme) return;

        Object.keys(scheme).forEach(key => {
            if (theme === 'amoled' && AMOLED_KEYS.indexOf(key) < 0) return;
            style.setProperty(key, scheme[key]);
            appliedKeys.push(key);
        });
    }

    function apply(mode) {
        const theme = effective(mode);
        const root = document.documentElement;
        root.setAttribute('data-theme', theme);
        root.style.colorScheme = DARK_THEMES.indexOf(theme) >= 0 ? 'dark' : 'light';
        applyPalette(theme);
        return theme;
    }

    // Сообщаем приложению цвет фона темы — им красятся системные панели и фон под ними (ThemeInterop.cs)
    function syncNative() {
        const theme = document.documentElement.getAttribute('data-theme');
        const style = getComputedStyle(document.documentElement);
        const colors = ['surface', 'on-surface', 'on-surface-variant', 'primary', 'on-primary']
            .map(role => style.getPropertyValue('--md-' + role).trim());
        if (window.DotNet && window.DotNet.invokeMethodAsync) {
            window.DotNet.invokeMethodAsync('E2E.Droid', 'ApplyNativeTheme', DARK_THEMES.indexOf(theme) >= 0, colors)
                .catch(() => { });
        }
    }

    function setDynamicPalette(p) {
        write(PALETTE_KEY, p && (p.light || p.dark) ? JSON.stringify(p) : null);
        apply(savedMode());
        syncNative();
    }

    // Палитра обоев может поменяться, пока приложение находится в фоне.
    // Android до 12 возвращает null: остаются фиксированные цвета подходящей темы.
    document.addEventListener('visibilitychange', () => {
        if (document.visibilityState !== 'visible' || refreshingPalette ||
            !window.DotNet || !window.DotNet.invokeMethodAsync) return;
        refreshingPalette = true;
        window.DotNet.invokeMethodAsync('E2E.Droid', 'ReadDynamicPalette')
            .then(setDynamicPalette)
            .catch(() => { })
            .finally(() => { refreshingPalette = false; });
    });

    // До первой отрисовки, чтобы не мигнуть чужой темой
    apply(savedMode());

    systemDark.addEventListener('change', () => {
        if (savedMode() === 'system') {
            apply('system');
            syncNative();
        }
    });

    // Пока открыта клавиатура, прячем нижнюю панель вкладок — иначе она всплывает над клавиатурой
    function isTextField(el) {
        return el && !el.readOnly && !el.disabled && (el.tagName === 'TEXTAREA' ||
            (el.tagName === 'INPUT' && ['text', 'search', 'tel', 'url', 'email', 'password', 'number'].indexOf(el.type) >= 0));
    }
    document.addEventListener('focusin', e => {
        if (isTextField(e.target)) document.body.classList.add('kb-open');
    });
    document.addEventListener('focusout', () => {
        setTimeout(() => {
            if (!isTextField(document.activeElement)) document.body.classList.remove('kb-open');
        }, 50);
    });

    const exportDialogs = new WeakMap();
    window.e2e = {
        browserBook: {
            open: dialog => {
                if (!dialog.open) dialog.showModal();
                dialog.querySelector('input')?.focus();
            },
            close: dialog => { if (dialog.open) dialog.close(); }
        },
        // Секреты остаются в компоненте: этот помощник управляет только фокусом и закрытием окна.
        accountExportDialog: {
            open: (dialog, receiver) => {
                if (!exportDialogs.has(dialog)) {
                    const clearInput = () => dialog.querySelectorAll('input[type="password"]').forEach(input => { input.value = ''; });
                    const state = { opener: null };
                    const onCancel = event => {
                        event.preventDefault();
                        clearInput();
                        receiver.invokeMethodAsync('CancelExportDialog').catch(() => {}).finally(() => {
                            if (dialog.open) dialog.close();
                        });
                    };
                    const onClose = () => {
                        clearInput();
                        if (state.opener?.isConnected) state.opener.focus();
                        receiver.invokeMethodAsync('OnExportDialogClosed').catch(() => {});
                    };
                    dialog.addEventListener('cancel', onCancel);
                    dialog.addEventListener('close', onClose);
                    exportDialogs.set(dialog, Object.assign(state, { onCancel, onClose, clearInput }));
                }
                if (!dialog.open) {
                    exportDialogs.get(dialog).opener = document.activeElement;
                    dialog.showModal();
                    dialog.querySelector('[autofocus]')?.focus();
                }
            },
            close: dialog => { if (dialog.open) dialog.close(); },
            dispose: dialog => {
                const handlers = exportDialogs.get(dialog);
                if (handlers) {
                    handlers.clearInput();
                    dialog.removeEventListener('cancel', handlers.onCancel);
                    dialog.removeEventListener('close', handlers.onClose);
                    exportDialogs.delete(dialog);
                    if (handlers.opener?.isConnected) handlers.opener.focus();
                }
                if (dialog.open) dialog.close();
            }
        },
        // Между двумя requestAnimationFrame браузер получает возможность отрисовать первый кадр.
        afterFirstPaint: () => new Promise(resolve => requestAnimationFrame(() => requestAnimationFrame(() => resolve()))),
        // 'system' | 'light' | 'dark' | 'amoled' | 'eink'
        getThemeMode: () => savedMode(),
        // Запоминает выбор и возвращает итоговую тему (без 'system')
        setThemeMode: mode => {
            try {
                if (mode === 'system' || MODES.indexOf(mode) < 0) localStorage.removeItem(THEME_KEY);
                else localStorage.setItem(THEME_KEY, mode);
            } catch (e) { }
            const theme = apply(mode);
            syncNative();
            return theme;
        },
        syncNative: syncNative,
        // Палитра Material You от Android (null — у системы её нет); запоминается для следующего запуска
        setDynamicPalette: setDynamicPalette,
        getDynamicEnabled: () => dynamicEnabled(),
        setDynamicEnabled: enabled => {
            write(DYNAMIC_KEY, enabled ? null : '0');
            apply(savedMode());
            syncNative();
        },
        blur: () => { if (document.activeElement) document.activeElement.blur(); },
        scrollToBottom: id => {
            const el = document.getElementById(id);
            if (el) el.scrollTop = el.scrollHeight;
        }
    };
})();
