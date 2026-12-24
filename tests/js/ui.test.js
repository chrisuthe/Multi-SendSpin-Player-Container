const { test } = require('node:test');
const assert = require('node:assert/strict');
const { readFileSync } = require('node:fs');
const { join } = require('node:path');
const { JSDOM } = require('jsdom');

const read = file => readFileSync(join(__dirname, '../../src/MultiRoomAudio/wwwroot', file), 'utf8');
const page = new JSDOM(read('index.html')).window.document;
const markup = ['remapSinkModal', 'wizardContent', 'addGpioBoardModal'].map(id => page.getElementById(id).outerHTML).join('');
const scripts = ['js/utils.js', 'js/wizard.js', 'js/app.js'].map(read);

async function loadUI(t) {
    // Compile the real inline handlers, but load scripts after startup events to skip network initialization.
    const { window } = new JSDOM(markup, { runScripts: 'dangerously' });
    t.after(() => window.close());
    const { document } = window;
    await new Promise(resolve => document.addEventListener('DOMContentLoaded', resolve));
    window.bootstrap = { Modal: class { show() {} hide() {} } };
    for (const source of scripts) {
        const script = document.createElement('script');
        script.textContent = source;
        document.head.append(script);
    }
    return window;
}

test('line-in status survives player refresh and removes the PIN when collapsed', async t => {
    const { window } = new JSDOM(page.getElementById('playersView').outerHTML, { runScripts: 'outside-only' });
    t.after(() => window.close());
    const doc = window.document;
    window.fetch = async path => ({
        ok: true,
        json: async () => path.endsWith('/devices') ? [] : [{ name: '<b>Vinyl</b>', status: 'Pair', pin: '123 456' }]
    });
    window.eval(read('js/line-ins.js'));
    doc.getElementById('players-container').replaceChildren();
    const section = doc.getElementById('line-ins');
    section.open = true;
    await new Promise(resolve => section.addEventListener('toggle', resolve, { once: true }));
    await new Promise(resolve => setImmediate(resolve));
    const list = doc.getElementById('line-in-list');
    assert.match(list.textContent, /<b>Vinyl<\/b>: Pair.*PIN 123 456/);
    assert.equal(list.querySelector('b'), null);
    section.open = false;
    await new Promise(resolve => section.addEventListener('toggle', resolve, { once: true }));
    assert.equal(list.textContent, '');
});

test('GPIO dialog rejects duplicate and empty lines and submits ordered active-low wiring', async t => {
    const ui = await loadUI(t);
    ui.showAddGpioBoardDialog();
    const lines = ui.document.getElementById('gpioLines');
    ui.document.getElementById('gpioPolarity').value = 'low';
    const requests = [];
    ui.fetch = async (_, options) => {
        requests.push(JSON.parse(options.body));
        return { ok: true, json: async () => ({}) };
    };
    ui.loadTriggers = async () => {};
    ui.showAlert = () => {};
    for (const value of ['17,17', '17,', '28', '27,17,22']) {
        lines.value = value;
        await ui.addGpioBoard();
    }
    assert.deepEqual(requests, [{ boardType: 'Gpio', displayName: null, gpio: { lines: [27, 17, 22], activeLow: true } }]);
});

test('long slugs leave room for channels and the first free ordinal', async t => {
    const { buildRemapSinkDefaults } = await loadUI(t);
    const taken = ['A'.repeat(94) + '_fl_fr', 'A'.repeat(92) + '_fl_fr_2'];
    const result = buildRemapSinkDefaults('A'.repeat(300), ['front-left', 'front-right'], taken);
    assert.equal(result.name, 'A'.repeat(92) + '_fl_fr_3');
});

test('only duplicate labels with a known card number get a suffix', async t => {
    const { makeCardDisambiguator } = await loadUI(t);
    const items = [['USB', 0], ['USB', null], ['HDMI', 2]];
    const label = makeCardDisambiguator(items, item => item[0], item => item[1]);
    assert.deepEqual(items.map(label), ['USB (card 0)', 'USB', 'HDMI']);
});

test('off delay clamps numeric input and falls back to the saved delay or 60', async t => {
    const { coerceOffDelay } = await loadUI(t);
    assert.equal(coerceOffDelay('45', 90), 45);
    assert.equal(coerceOffDelay('-1', 90), 0);
    assert.equal(coerceOffDelay('3601', 90), 3600);
    assert.equal(coerceOffDelay('', 0), 0);
    assert.equal(coerceOffDelay(null, 90), 90);
    assert.equal(coerceOffDelay('invalid', NaN), 60);
});

const device = { id: 'dac', name: 'USB DAC', cardIndex: 2, maxChannels: 8, defaultSampleRate: 48000 };
const duplicates = [device, { ...device, id: 'second', cardIndex: 5 }];
const surround = ['front-left', 'front-right', 'rear-left', 'rear-right', 'front-center', 'lfe', 'side-left', 'side-right'];

test('basic remaps require complete pairs in the actual multichannel map', async t => {
    const { basicRemapPairs } = await loadUI(t);
    const names = (channelMap, maxChannels = channelMap?.length) => Array.from(
        basicRemapPairs({ ...device, channelMap, maxChannels }, 'DAC', [], []), p => p.request.name);
    assert.deepEqual(names(surround), ['DAC_fl_fr', 'DAC_fc_lfe', 'DAC_rl_rr', 'DAC_sl_sr']);
    assert.deepEqual(names(surround.slice(0, 6)), ['DAC_fl_fr', 'DAC_fc_lfe', 'DAC_rl_rr']);
    assert.deepEqual(names(surround.slice(0, 2)), []);
    assert.deepEqual(names(null, 8), []);
    assert.deepEqual(names(['front-left', 'side-right', 'side-left', 'lfe'], 8), ['DAC_sl_sr']);
});

async function form(t, wizard, devices = [device], sinks = []) {
    const window = await loadUI(t);
    const byId = id => window.document.getElementById(id);
    // Classic scripts share lexical bindings (Wizard, devices, customSinks), not window properties.
    const Wizard = window.eval('Wizard');
    Wizard.devices = devices;
    Wizard.customSinks = sinks;
    window.eval(`
        devices = Wizard.devices;
        customSinks = Object.fromEntries(Wizard.customSinks.map(s => [s.name, s]));
    `);

    function open(editData) {
        if (wizard) byId('wizardContent').innerHTML = Wizard.renderSinks();
        else window.openRemapSinkModal(editData);
    }
    open();
    const ids = wizard ? {
        master: 'wizardRemapMaster', name: 'wizardRemapName', desc: 'wizardRemapDesc',
        left: 'wizardRemapLeft', right: 'wizardRemapRight', mono: 'wizardOutputModeMono', channel: 'wizardRemapMono'
    } : {
        master: 'remapMasterDevice', name: 'remapSinkName', desc: 'remapSinkDesc',
        left: 'leftChannel', right: 'rightChannel', mono: 'outputModeMono', channel: 'monoChannel'
    };
    const field = key => byId(ids[key]);
    function change(key, value) {
        const input = field(key);
        input.value = value;
        input.dispatchEvent(new window.Event(input.tagName === 'SELECT' ? 'change' : 'input', { bubbles: true }));
    }
    return { window, Wizard, byId, open, field, change };
}

for (const wizard of [false, true]) {
    const ui = wizard ? 'wizard' : 'dialog';

    test(`${ui}: skips existing pairs by master, keeps successes and retries only failures`, async t => {
        const channelMappings = [{ masterChannel: 'front-right' }, { masterChannel: 'front-left' }];
        const { byId, window, change } = await form(t, wizard, [{ ...device, channelMap: surround }], [
            { id: 'Office', name: 'Office', masterSink: 'dac', channelMappings, type: 'remap' },
            { id: 'USB_DAC_rl_rr', name: 'USB_DAC_rl_rr', masterSink: 'other', type: 'remap',
                channelMappings: [{ masterChannel: 'rear-left' }, { masterChannel: 'rear-right' }] }
        ]);
        const sent = [];
        window.refreshDevices = async () => {};
        window.fetch = async (url, options) => {
            assert.equal(url, './api/sinks/remap');
            sent.push(JSON.parse(options.body));
            return { ok: sent.length !== 1, json: async () => ({ message: 'busy' }) };
        };
        change('master', 'dac');
        const panel = byId(wizard ? 'wizardBasicRemaps' : 'basicRemaps');
        const inputs = panel.querySelectorAll('input');
        assert.ok(inputs[0].disabled);
        assert.match(panel.textContent, /Office \(already set up\)/);
        inputs[3].click();
        const button = panel.querySelector('button');
        await button.onclick();
        assert.deepEqual(sent.map(s => s.name), ['USB_DAC_fc_lfe', 'USB_DAC_rl_rr_2']);
        assert.ok(sent.every(s => s.remix === false && s.channels === 2 && s.masterSink === 'dac'));
        assert.deepEqual(sent[0].channelMappings, [
            { outputChannel: 'front-left', masterChannel: 'front-center' },
            { outputChannel: 'front-right', masterChannel: 'lfe' }
        ]);
        assert.match(panel.textContent, /Failed: USB_DAC_fc_lfe: busy/);
        await button.onclick();
        assert.equal(sent.length, 3);
        assert.equal(sent[2].name, 'USB_DAC_fc_lfe');
        assert.ok(button.disabled);
        change('master', 'dac');
        assert.equal(panel.querySelectorAll('input:disabled').length, 3);
    });

    test(`${ui}: waits for a master and follows both channel selectors`, async t => {
        const { field, change } = await form(t, wizard);
        change('master', '');
        assert.equal(field('name').value, '');
        assert.equal(field('desc').value, '');
        change('master', 'dac');
        assert.equal(field('name').value, 'USB_DAC_fl_fr');
        assert.equal(field('desc').value, 'USB DAC Front Left Front Right');
        change('left', 'rear-left');
        assert.equal(field('name').value, 'USB_DAC_rl_fr');
        change('right', 'rear-right');
        assert.equal(field('name').value, 'USB_DAC_rl_rr');
        assert.equal(field('desc').value, 'USB DAC Rear Left Rear Right');
    });

    test(`${ui}: preserves each edited field independently until reopened`, async t => {
        const { field, change, open } = await form(t, wizard);
        change('master', 'dac');
        change('name', 'Kitchen');
        change('left', 'rear-left');
        assert.equal(field('name').value, 'Kitchen');
        assert.equal(field('desc').value, 'USB DAC Rear Left Front Right');
        open();
        change('master', 'dac');
        change('desc', 'My speakers');
        change('right', 'rear-right');
        assert.equal(field('name').value, 'USB_DAC_fl_rr');
        assert.equal(field('desc').value, 'My speakers');
        open();
        change('master', 'dac');
        assert.equal(field('desc').value, 'USB DAC Front Left Front Right');
    });

    test(`${ui}: avoids existing sink names`, async t => {
        const sink = { id: 'USB_DAC_fl_fr', name: 'USB_DAC_fl_fr', type: 'remap' };
        const { field, change } = await form(t, wizard, [device], [sink]);
        change('master', 'dac');
        assert.equal(field('name').value, 'USB_DAC_fl_fr_2');
    });

    test(`${ui}: long labels keep a valid channel suffix within API limits`, async t => {
        const { field, change } = await form(t, wizard, [{ ...device, name: 'USB / DAC! '.repeat(30) }]);
        change('master', 'dac');
        assert.match(field('name').value, /^[a-zA-Z0-9_.-]{1,94}_fl_fr$/);
        assert.ok(field('desc').value.length > 0 && field('desc').value.length <= 200);
    });

    test(`${ui}: duplicate master labels carry card numbers into the name`, async t => {
        const { field, change } = await form(t, wizard, duplicates);
        change('master', 'second');
        assert.match(field('master').selectedOptions[0].text, /USB DAC \(card 5\)/);
        assert.equal(field('name').value, 'USB_DAC_card_5_fl_fr');
        assert.equal(field('desc').value, 'USB DAC (card 5) Front Left Front Right');
    });

    for (const mode of ['mono', 'stereo']) {
        test(`${ui}: submits ${mode} without remixing`, async t => {
            const { window, Wizard, field, change } = await form(t, wizard);
            change('master', 'dac');
            if (mode === 'mono') {
                field('mono').click();
                change('channel', 'rear-left');
                assert.equal(field('name').value, 'USB_DAC_rl');
                assert.equal(field('desc').value, 'USB DAC Rear Left');
            }
            const calls = [];
            window.fetch = async (url, options) => {
                calls.push({ url, ...options });
                return { ok: true, json: async () => ({}) };
            };
            window.refreshSinks = window.refreshDevices = window.showAlert = () => {};
            if (wizard) await Wizard.createRemapSink();
            else await window.createRemapSink();
            assert.equal(calls.length, 1);
            assert.equal(calls[0].url, './api/sinks/remap');
            assert.equal(calls[0].method, 'POST');
            const body = JSON.parse(calls[0].body);
            assert.equal(body.remix, false);
            assert.equal(body.channels, mode === 'mono' ? 1 : 2);
            assert.deepEqual(body.channelMappings.map(m => m.masterChannel),
                mode === 'mono' ? ['rear-left'] : ['front-left', 'front-right']);
        });
    }
}

test('dialog: editing keeps the disabled name and existing description', async t => {
    const { open, field, change } = await form(t, false);
    open({ name: 'Kitchen', description: 'Existing speakers', masterSink: 'dac' });
    change('right', 'rear-right');
    assert.equal(field('name').disabled, true);
    assert.equal(field('name').value, 'Kitchen');
    assert.equal(field('desc').value, 'Existing speakers');
});

test('wizard: combine and identify distinguish identical cards', async t => {
    const { Wizard, byId } = await form(t, true, duplicates);
    assert.equal(byId('wizard-combine-dac').labels[0].textContent.trim(), 'USB DAC (card 2)');
    byId('wizardContent').innerHTML = Wizard.renderIdentify();
    assert.equal(byId('device-row-second').querySelector('h6').textContent.trim(), 'USB DAC (card 5)');
});
