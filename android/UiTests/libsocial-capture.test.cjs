// Выполняем настоящий скрипт WebView на синтетических состояниях официального auth store.
const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const vm = require('node:vm');
const source = fs.readFileSync(path.join(__dirname, '../E2E.Droid/Services/LibSocialBrowserSession.cs'), 'utf8');
const template = source.match(/CaptureScriptTemplate = """\r?\n([\s\S]*?)\r?\n\s*""";/)[1];
const origin = 'https://ranobelib.me';
const script = template.replace('__EXPECTED_ORIGIN__', JSON.stringify(origin));
const invalid = '__E2E_LIBSOCIAL_INVALID_SESSION__';

function browser(value, pageOrigin = origin, pathname = '/ru/123--book', expectedOrigin = origin) {
    const state = { value, reads: [] };
    state.run = () => vm.runInNewContext(template.replace('__EXPECTED_ORIGIN__', JSON.stringify(expectedOrigin)), {
        location: { origin: pageOrigin, pathname }, TextEncoder,
        localStorage: { getItem: key => { state.reads.push(key); return state.value; } }
    }, { timeout: 1000 });
    return state;
}

test('выбранное зеркало читает собственный сеанс, но не storage основного адреса, IdP и другого зеркала', () => {
    const mirror = 'https://v2.shlib.life';
    const value = '{"token":{"access_token":"synthetic-mirror-token"}}';
    const selected = browser(value, mirror, '/ru', mirror);
    assert.equal(selected.run(), 'synthetic-mirror-token');
    assert.deepEqual(selected.reads, ['auth']);
    for (const [pageOrigin, pathname] of [
        ['https://v2.slashlib.me', '/ru'], ['https://auth.hentaicdn.org', '/'],
        ['https://other-mirror.example', '/ru'], [mirror + ':8443', '/ru'],
        [mirror + '.evil.example', '/ru'], [mirror, '/ru/front/auth/oauth/callback'],
        [mirror, '/ru/front/%61uth/oauth/callback']
    ]) {
        const state = browser(value, pageOrigin, pathname, mirror);
        assert.equal(state.run(), null);
        assert.deepEqual(state.reads, []);
    }
});

test('захват читает только текущий auth.token.access_token; logout и смена аккаунта не используют старый токен', () => {
    const state = browser(JSON.stringify({ token: { access_token: 'first-private-token', refresh_token: 'unused' }, auth: { id: 1 } }));
    assert.equal(state.run(), 'first-private-token');
    state.value = JSON.stringify({ token: null });
    assert.equal(state.run(), null);
    state.value = JSON.stringify({ token: { access_token: 'second-private-token' } });
    assert.equal(state.run(), 'second-private-token');
    state.value = null;
    assert.equal(state.run(), null);
    assert.deepEqual(state.reads, ['auth', 'auth', 'auth', 'auth']);
});

test('IdP, чужой сайт и незавершённый OAuth не дают прочитать storage', () => {
    for (const [pageOrigin, pathname] of [
        ['https://auth.lib.social', '/auth/login'], ['https://ranobelib.me.evil.example', '/'],
        ['http://ranobelib.me', '/'], ['https://ranobelib.me:444', '/'],
        [origin, '/ru/front/auth'], [origin, '/ru/front/auth/oauth/callback'],
        [origin, '/auth/login'], [origin, '/ru/front/%61uth/oauth/callback'], [origin, '/AUTH/login']
    ]) {
        const state = browser('{"token":{"access_token":"private-token"}}', pageOrigin, pathname);
        assert.equal(state.run(), null);
        assert.deepEqual(state.reads, []);
    }
});

test('повреждённый store, неверные типы и управляющие символы возвращают только безопасный маркер', () => {
    for (const value of ['{private', '42', '[]', '{"token":[]}', '{"token":false}',
        '{"token":{"access_token":42}}', JSON.stringify({ token: { access_token: 'private\nheader' } }),
        JSON.stringify({ token: { access_token: 'private token' } }), JSON.stringify({ token: { access_token: '<private>' } })]) {
        assert.equal(browser(value).run(), invalid);
    }
    for (const value of [null, '', 'null', '{}', '{"token":null}', '{"token":{}}']) {
        assert.equal(browser(value).run(), null);
    }
});

test('размеры ограничены UTF-8 байтами, включая многобайтные токены и большой auth профиль', () => {
    const ascii = 'a'.repeat(65536);
    assert.equal(browser(JSON.stringify({ token: { access_token: ascii } })).run(), ascii);
    assert.equal(browser(JSON.stringify({ token: { access_token: ascii + 'b' } })).run(), invalid);
    assert.equal(browser(JSON.stringify({ token: { access_token: 'я'.repeat(32769) } })).run(), invalid);
    assert.equal(browser(JSON.stringify({ token: { access_token: 'private' }, unused: 'я'.repeat(524288) })).run(), invalid);
});

test('недоступный localStorage не выбрасывает сообщение сайта наружу', () => {
    const result = vm.runInNewContext(script, {
        location: { origin, pathname: '/' }, TextEncoder,
        localStorage: { getItem() { throw new Error('private storage message'); } }
    });
    assert.equal(result, invalid);
});
