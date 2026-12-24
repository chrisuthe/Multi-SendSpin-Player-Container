(() => {
    const section = document.getElementById('line-ins');
    const form = document.getElementById('line-in-form');
    const list = document.getElementById('line-in-list');
    const device = document.getElementById('line-in-device');
    const error = document.getElementById('line-in-error');
    let timer;
    let previous;

    async function request(path = '', method = 'GET', body) {
        const response = await fetch(`./api/line-ins${path}`, {
            method,
            headers: body ? { 'Content-Type': 'application/json' } : {},
            body: JSON.stringify(body)
        });
        if (!response.ok) {
            const data = await response.json().catch(() => ({}));
            throw new Error(data.message || 'Could not update line-ins. Refresh and try again.');
        }
        return response.status === 204 ? null : response.json();
    }

    async function inputs() {
        try {
            error.textContent = '';
            const devices = await request('/devices');
            device.replaceChildren(new Option(devices.length ? 'Choose an input' : 'No inputs available', ''));
            for (const d of devices) device.add(new Option(d.description, d.id));
        } catch (e) {
            error.textContent = e.message;
        }
    }

    function button(label, style, action) {
        const el = document.createElement('button');
        el.className = `btn btn-sm btn-${style}`;
        el.textContent = label;
        el.onclick = async () => {
            try {
                error.textContent = '';
                await action();
                await refresh();
            } catch (e) {
                error.textContent = e.message;
            }
        };
        return el;
    }

    async function refresh() {
        try {
            const sources = await request();
            if (!section.open || JSON.stringify(sources) === previous) return;
            previous = JSON.stringify(sources);
            list.replaceChildren();
            for (const source of sources) {
                const row = document.createElement('div');
                row.className = 'd-flex flex-wrap align-items-center gap-2 border-top py-2';
                const text = document.createElement('span');
                text.className = 'me-auto text-break';
                text.textContent = `${source.name}: ${source.status}`;
                if (source.pin) text.textContent += ` — PIN ${source.pin}`;
                row.append(text);
                if (source.gesture) row.append(button('Allow pairing', 'primary', () =>
                    request(`/${source.id}/pair`, 'POST')));
                row.append(button('Delete', 'outline-danger', () => {
                    if (confirm(`Delete ${source.name} and its pairing?`)) return request(`/${source.id}`, 'DELETE');
                }));
                list.append(row);
            }
        } catch (e) {
            previous = undefined;
            list.textContent = 'Line-in status unavailable';
        }
    }

    form.onsubmit = async event => {
        event.preventDefault();
        try {
            error.textContent = '';
            await request('', 'POST', {
                name: document.getElementById('line-in-name').value.trim(),
                device: device.value,
                server: document.getElementById('line-in-server').value.trim() || null
            });
            form.reset();
            await refresh();
        } catch (e) {
            error.textContent = e.message;
        }
    };
    document.getElementById('line-in-refresh').onclick = inputs;
    section.ontoggle = () => {
        clearInterval(timer);
        previous = undefined;
        list.replaceChildren();
        if (section.open) {
            inputs();
            refresh();
            timer = setInterval(refresh, 2000);
        }
    };
})();
