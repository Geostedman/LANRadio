// Adds the radio stations to Jellyfin's own web interface: a section under "My Media" on the home
// page and a link in the top bar. Loaded by JellyfinPageFilter. Jellyfin has no official hook for
// this, so everything here only ever adds elements, and does nothing if the page looks different.
(() => {
  'use strict';
  if (window.lanRadioHome || !document.currentScript) return;
  window.lanRadioHome = true;

  const BASE = new URL('./', document.currentScript.src).href;          // .../Radio/
  const ITEMS = new URL('../Items/', BASE).href;
  const ICON = 'M3.24 6.15C2.51 6.43 2 7.17 2 8v12a2 2 0 0 0 2 2h16a2 2 0 0 0 2-2V8c0-1.11-.89-2-2-2H8.3l8.26-3.34L15.88 1 3.24 6.15zM7 20c-1.66 0-3-1.34-3-3s1.34-3 3-3 3 1.34 3 3-1.34 3-3 3zm13-8h-2v-2h-2v2H4V8h16v4z';
  const chapters = {};
  let stations = [], timer = null;

  const esc = s => String(s ?? '').replace(/[&<>"]/g, c => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;' }[c]));
  const onAir = s => s.state === 'Playing' || s.state === 'Starting' || s.state === 'Paused';
  const label = () => stations.some(onAir) ? 'Now Playing' : 'Radio';
  const stationUrl = s => BASE + encodeURIComponent(s.id) + '/';
  const topUrl = () => stations.length === 1 ? stationUrl(stations[0]) : BASE;
  const fmt = t => { t = Math.max(0, Math.floor(t)); const h = Math.floor(t / 3600), m = Math.floor(t % 3600 / 60), x = String(t % 60).padStart(2, '0');
    return h ? `${h}:${String(m).padStart(2, '0')}:${x}` : `${m}:${x}`; };

  const style = document.createElement('style');
  style.textContent = `
    .lanradio-row { display:flex; overflow-x:auto; scrollbar-width:none; }
    .lanradio-row::-webkit-scrollbar { display:none; }
    .lanradio-row .lanradio-card:first-child .cardBox { margin-left:0; }
    .lanradio-card { display:block; flex:none; text-decoration:none; color:inherit; }
    .lanradio-art { position:absolute; inset:0; overflow:hidden; background:#12384f; border-radius:inherit; }
    .lanradio-art i { position:absolute; inset:-12%; background:center/cover no-repeat; filter:blur(14px) brightness(.5); }
    .lanradio-art b { position:absolute; inset:0; background:center/contain no-repeat; }
    .lanradio-badge { position:absolute; left:.6em; top:.6em; padding:.25em .65em; border-radius:1em; font-size:.8em; font-weight:700; color:#fff; background:rgba(0,0,0,.72); }
    .lanradio-badge.live { background:#c62f36; }
    .lanradio-bar { position:absolute; left:0; right:0; bottom:0; height:4px; background:rgba(0,0,0,.55); }
    .lanradio-bar span { display:block; height:100%; background:#00a4dc; }
    .lanradio-card:focus-visible .cardScalable { outline:3px solid #00a4dc; outline-offset:2px; }
    .lanradio-live::after { content:""; width:8px; height:8px; margin-left:6px; border-radius:50%; background:#e5484d; flex:none; }
    .lanradio-icon { position:relative; }
    .lanradio-icon.lanradio-live::after { position:absolute; right:8px; top:8px; margin:0; }`;
  document.head.appendChild(style);

  // ---------- home page section ----------
  function chapterOf(s) {
    const list = chapters[s.itemId];
    if (!list) return '';
    let name = '';
    for (const c of list) if (c.start <= s.position + 0.5) name = c.name;
    return name;
  }
  function card(s) {
    const art = s.imageItemId ? `${ITEMS}${s.imageItemId}/Images/Primary?maxHeight=480&quality=90` : `${BASE}icon-512.png?v=2`;
    const badge = s.state === 'Paused' ? 'Paused' : onAir(s) ? 'Live' : 'Off air';
    const where = [chapterOf(s), s.title && s.duration ? `${fmt(s.position)} of ${fmt(s.duration)}` : ''].filter(Boolean).join(' · ');
    const listening = s.listeners ? ` · ${s.listeners} listening` : '';
    return `<a class="card overflowBackdropCard card-hoverable lanradio-card" href="${esc(stationUrl(s))}" target="_blank" rel="noopener" title="${esc(s.name)}">
      <div class="cardBox cardBox-bottompadded"><div class="cardScalable"><div class="cardPadder cardPadder-overflowBackdrop"></div>
        <div class="cardContent"><div class="lanradio-art"><i style="background-image:url('${esc(art)}')"></i><b style="background-image:url('${esc(art)}')"></b></div>
          <span class="lanradio-badge${badge === 'Live' ? ' live' : ''}">${badge}${listening}</span>
          ${s.duration ? `<div class="lanradio-bar"><span style="width:${Math.min(100, s.position / s.duration * 100).toFixed(1)}%"></span></div>` : ''}
        </div></div>
        <div class="cardText cardTextCentered cardText-first">${esc(s.name)}</div>
        <div class="cardText cardTextCentered cardText-secondary">${esc(where || 'Tap to start')}</div>
      </div></a>`;
  }
  function placeSection() {
    const home = document.querySelector('#homeTab .homeSectionsContainer');
    if (!home) return;
    let section = home.querySelector('.lanradio-section');
    if (!stations.length) { if (section) section.remove(); return; }
    const tile = home.querySelector('.card[data-type="CollectionFolder"], .card[data-type="UserView"], .homeLibraryButtonContainer');
    let media = tile;
    while (media && media.parentElement !== home) media = media.parentElement;
    const before = media ? media.nextElementSibling : home.firstElementChild;
    if (!section) {
      section = document.createElement('div');
      section.className = 'verticalSection lanradio-section';
      section.innerHTML = '<h2 class="sectionTitle sectionTitle-cards padded-left"></h2><div class="lanradio-row padded-left padded-right"></div>';
    }
    if (!section.parentElement || (before !== section && section.previousElementSibling !== media)) home.insertBefore(section, before);
    const title = section.firstElementChild, row = section.lastElementChild, html = stations.map(card).join('');
    if (title.textContent !== label()) title.textContent = label();
    if (row.dataset.html !== html) { row.dataset.html = html; row.innerHTML = html; }
  }

  // ---------- top bar ----------
  // Copies a neighbouring button so it follows Jellyfin's look (and any custom theme).
  function copyButton(source, cls, text) {
    const a = document.createElement('a');
    for (const n of source.classList) if (n !== 'hide' && !/primary/i.test(n)) a.classList.add(n);
    a.classList.add('lanradio-top', cls);
    a.target = '_blank'; a.rel = 'noopener';
    a.style.color = 'inherit';
    const old = source.querySelector('svg, .material-icons');
    const size = old && old.tagName !== 'svg' ? ' style="width:1em;height:1em;fill:currentColor"' : '';
    const svg = `<svg class="${esc(old && old.tagName === 'svg' ? old.getAttribute('class') : '')}" viewBox="0 0 24 24" aria-hidden="true"${size}><path d="${ICON}"/></svg>`;
    const holder = source.querySelector('.MuiButton-startIcon');
    a.innerHTML = (holder ? `<span class="${esc(holder.className)}">${svg}</span>` : svg) + (text ? '<span class="lanradio-label"></span>' : '');
    return a;
  }
  function placeTop(source, cls, text, after) {
    if (!source) return;
    let a = source.parentElement.querySelector('.' + cls);
    if (!stations.length) { if (a) a.remove(); return; }
    if (!a) { a = copyButton(source, cls, text); source.parentElement.insertBefore(a, after ? source.nextSibling : source); }
    const name = label(), span = a.querySelector('.lanradio-label');
    if (a.href !== topUrl()) a.href = topUrl();
    if (span && span.textContent !== name) span.textContent = name;
    if (a.title !== name) { a.title = name; a.setAttribute('aria-label', name); }
    const live = stations.some(s => onAir(s) && s.state !== 'Paused');
    if (a.classList.contains('lanradio-live') !== live) a.classList.toggle('lanradio-live', live);
  }
  function placeLinks() {
    const bar = document.querySelector('.MuiToolbar-root');
    const favorites = bar && bar.querySelector('a[href$="/home?tab=1"]');
    const icon = bar && bar.querySelector('.lanradio-icon');
    if (favorites) {                                                              // wide screens
      if (icon) icon.remove();
      placeTop(favorites, 'lanradio-nav', true, true);
    } else if (bar && matchMedia('(max-width: 899.95px)').matches) {              // phones
      placeTop(bar.querySelector('a[href$="/search"]'), 'lanradio-icon', false, false);
    }
    placeTop(document.querySelector('.headerRight .headerSearchButton'), 'lanradio-icon', false, false); // older layout
  }

  // ---------- keeping up to date ----------
  function place() {
    try { placeSection(); placeLinks(); } catch (e) { console.warn('[LAN Radio]', e); }
  }
  async function refresh() {
    clearTimeout(timer);
    if (!document.hidden) {
      try {
        const r = await fetch(BASE + 'now', { cache: 'no-store' });
        stations = r.ok ? await r.json() : [];
        for (const s of stations) {
          if (!s.itemId || chapters[s.itemId]) continue;
          chapters[s.itemId] = [];
          fetch(`${BASE}${encodeURIComponent(s.id)}/chapters?itemId=${s.itemId}`)
            .then(c => c.ok ? c.json() : []).then(list => { chapters[s.itemId] = list; place(); }).catch(() => { });
        }
      } catch (_) { /* server restarting: keep what is shown */ }
      place();
    }
    timer = setTimeout(refresh, document.querySelector('.lanradio-section') ? 10000 : 30000);
  }
  // Jellyfin rebuilds its pages as you navigate, so put things back whenever it does.
  let queued = false;
  new MutationObserver(() => {
    if (queued || !stations.length) return;
    queued = true;
    setTimeout(() => { queued = false; place(); }, 100);
  }).observe(document.body, { childList: true, subtree: true });
  document.addEventListener('visibilitychange', () => { if (!document.hidden) refresh(); });
  refresh();
})();
