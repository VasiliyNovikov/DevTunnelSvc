export const socketUrl = `wss://${location.host}${document.body.dataset.socket}`;
const status = document.querySelector('.viewer-status');
export function report(message, failed = false) {
    status.textContent = message;
    status.classList.toggle('error', failed);
}

document.querySelector('#fullscreen').addEventListener('click', async () => {
    try {
        if (document.fullscreenElement) await document.exitFullscreen();
        else await document.documentElement.requestFullscreen();
    } catch {
        report('Full screen unavailable.', true);
    }
});
