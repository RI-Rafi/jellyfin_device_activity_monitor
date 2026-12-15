(() => {
    if (window.__damProbe) return;
    window.__damProbe = true;
    // Seeking and resuming also fire "playing". Only arm again for another source or replay.
    const attempted = new WeakMap();
    let disabled = false;
    for (const event of ['emptied', 'ended']) {
        document.addEventListener(event, e => attempted.delete(e.target), true);
    }
    document.addEventListener('playing', async event => {
        const api = window.ApiClient;
        const player = event.target;
        if (disabled || !api || !(player instanceof HTMLMediaElement)) return;
        const source = player.currentSrc;
        if (attempted.get(player) === source) return;
        attempted.set(player, source);
        const controller = new AbortController();
        const timeout = setTimeout(() => controller.abort(), 30000);
        try {
            const headers = {};
            api.setRequestHeaders(headers);
            const options = { method: 'POST', cache: 'no-store', headers, signal: controller.signal, redirect: 'error' };
            // Jellyfin may send its playback-start notification after the DOM playing event.
            for (const delay of [400, 1200, 2500]) {
                await new Promise(resolve => setTimeout(resolve, delay));
                if (player.paused || attempted.get(player) !== source || window.ApiClient !== api) break;
                const started = performance.now();
                const response = await fetch(api.getUrl('DeviceActivityMonitor/Sample'), options);
                if (response.status === 204) continue;
                if (response.status === 404) disabled = true;
                if (!response.ok) break;
                const bytes = (await response.arrayBuffer()).byteLength;
                const elapsed = performance.now() - started;
                const id = response.headers.get('X-Activity-Test');
                if (id && bytes === 1000000) {
                    await fetch(api.getUrl('DeviceActivityMonitor/Result', { id, milliseconds: elapsed }), options);
                }
                break;
            }
        } catch { /* An unavailable test never interrupts playback. */ }
        finally { clearTimeout(timeout); }
    }, true);
})();
