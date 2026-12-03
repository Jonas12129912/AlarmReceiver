// Aufklappmenüs (<details class="exportmenu">) schließen bei Klick daneben und mit Escape.
document.addEventListener('click', e => {
    document.querySelectorAll('details.exportmenu[open]').forEach(d => {
        if (!d.contains(e.target)) d.removeAttribute('open');
    });
});
document.addEventListener('keydown', e => {
    if (e.key === 'Escape') document.querySelectorAll('details.exportmenu[open]').forEach(d => d.removeAttribute('open'));
});

// Handyansicht: Menü (body.navopen) schließen nach Klick auf einen Eintrag, daneben oder mit Escape.
document.addEventListener('click', e => {
    if (!document.body.classList.contains('navopen')) return;
    if (e.target.closest('.navtoggle')) return;
    if (e.target.closest('.navpanel a') || !e.target.closest('.topbar')) document.body.classList.remove('navopen');
});
document.addEventListener('keydown', e => {
    if (e.key === 'Escape') document.body.classList.remove('navopen');
});
