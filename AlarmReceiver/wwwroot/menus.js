// Aufklappmenüs (<details class="exportmenu">) schließen bei Klick daneben und mit Escape.
document.addEventListener('click', e => {
    document.querySelectorAll('details.exportmenu[open]').forEach(d => {
        if (!d.contains(e.target)) d.removeAttribute('open');
    });
});
document.addEventListener('keydown', e => {
    if (e.key === 'Escape') document.querySelectorAll('details.exportmenu[open]').forEach(d => d.removeAttribute('open'));
});
