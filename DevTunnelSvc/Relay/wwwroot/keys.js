for (const copy of document.querySelectorAll('[data-copy]')) {
    copy.addEventListener('click', async () => {
        try {
            await navigator.clipboard.writeText(copy.closest('article').querySelector('code').textContent);
            copy.textContent = 'Public key copied';
        } catch {
            copy.textContent = 'Select and copy manually';
        }
    });
}
