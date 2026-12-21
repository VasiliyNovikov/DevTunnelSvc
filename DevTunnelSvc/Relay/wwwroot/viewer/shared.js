export const socketUrl = `wss://${location.host}${document.body.dataset.socket}`;
const status = document.querySelector('.viewer-status');
export function report(message, failed = false) {
    status.textContent = message;
    status.classList.toggle('error', failed);
}

export function enableZoom(apply) {
    const zoomOut = document.querySelector('#zoom-out');
    const reset = document.querySelector('#zoom-reset');
    const zoomIn = document.querySelector('#zoom-in');
    let percent = 100;
    function setZoom(value) {
        percent = value;
        zoomOut.disabled = value === 50;
        zoomIn.disabled = value === 200;
        reset.disabled = value === 100;
        reset.textContent = `${value}%`;
        reset.setAttribute('aria-label', `Reset zoom (currently ${value}%)`);
        apply(value / 100);
    }
    zoomOut.addEventListener('click', () => setZoom(percent - 10));
    zoomIn.addEventListener('click', () => setZoom(percent + 10));
    reset.addEventListener('click', () => setZoom(100));
    setZoom(100);
}

const fullscreen = document.querySelector('#fullscreen');
// Embedded WebView2 does not own the top-level window. The desktop tab bar does.
if (fullscreen && window.chrome?.webview) fullscreen.remove();
else if (fullscreen) {
    document.addEventListener('fullscreenchange', () => {
        fullscreen.title = document.fullscreenElement ? 'Exit full screen' : 'Full screen';
        fullscreen.setAttribute('aria-label', fullscreen.title);
    });
    fullscreen.addEventListener('click', async () => {
        try {
            if (document.fullscreenElement) await document.exitFullscreen();
            else await document.documentElement.requestFullscreen();
        } catch {
            report('Full screen unavailable.', true);
        }
    });
}
