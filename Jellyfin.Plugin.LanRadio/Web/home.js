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
    .lanradio-icon.lanradio-live::after { position:absolute; right:8px; top:8px; margin:0; }
    .lanradio-panel { position:fixed; inset:0; z-index:100000; display:flex; flex-direction:column; background:#101418; color:#eef2f5; transition:transform .22s ease, visibility .22s; }
    .lanradio-panel.small { transform:translateY(100%); visibility:hidden; }
    .lanradio-panel iframe { flex:1; width:100%; border:0; background:#101418; }
    .lanradio-head { display:flex; align-items:center; gap:4px; padding:max(4px, env(safe-area-inset-top)) max(8px, env(safe-area-inset-right)) 4px max(8px, env(safe-area-inset-left)); background:#1a2027; font:600 15px system-ui, sans-serif; }
    .lanradio-head span { flex:1; text-align:center; overflow:hidden; text-overflow:ellipsis; white-space:nowrap; }
    .lanradio-head button, .lanradio-pill button { display:inline-flex; align-items:center; justify-content:center; min-width:44px; height:44px; padding:0; border:0; background:none; color:inherit; cursor:pointer; font:inherit; }
    .lanradio-panel svg, .lanradio-pill svg { width:24px; height:24px; fill:currentColor; flex:none; }
    .lanradio-pill { position:fixed; z-index:99999; right:calc(16px + env(safe-area-inset-right)); bottom:calc(16px + env(safe-area-inset-bottom)); display:flex; align-items:center; max-width:min(320px, calc(100vw - 32px)); border-radius:24px; background:#1a2027; color:#eef2f5; border:1px solid #36424e; box-shadow:0 6px 24px rgba(0,0,0,.5); font:600 14px system-ui, sans-serif; }
    body:has(.nowPlayingBar:not(.hide)) .lanradio-pill { bottom:calc(6em + env(safe-area-inset-bottom)); }
    .lanradio-pill .open { gap:8px; padding-left:14px; min-width:0; }
    .lanradio-pill .open span { overflow:hidden; text-overflow:ellipsis; white-space:nowrap; }
    .lanradio-pill[hidden] { display:none; }`;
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

  // ---------- station panel: the station page, inside Jellyfin ----------
  // Shrinking the panel keeps the page (and the sound) alive, so you can browse while listening.
  const SVG = d => `<svg viewBox="0 0 24 24" aria-hidden="true"><path d="${d}"/></svg>`;
  const CLOSE = SVG('M19 6.410 17.590 5 12 10.590 6.410 5 5 6.410 10.590 12 5 17.590 6.410 19 12 13.410 17.590 19 19 17.590 13.410 12z');
  let panel = null, pill = null, frame = null;
  const button = (cls, name, html) => `<button type="button" class="${cls}" title="${name}" aria-label="${name}">${html}</button>`;
  const isOpen = () => !!panel && !panel.classList.contains('small');

  function buildPanel() {
    panel = document.createElement('div');
    panel.className = 'lanradio-panel small';
    panel.setAttribute('role', 'dialog');
    panel.setAttribute('aria-label', 'LAN Radio');
    panel.innerHTML = `<div class="lanradio-head">${button('shrink', 'Keep listening and go back to Jellyfin', SVG('M7.410 8.590 12 13.170l4.590-4.580L18 10l-6 6-6-6z'))}<span>LAN Radio</span>` +
      `${button('browser', 'Open in browser', SVG('M19 19H5V5h7V3H5a2 2 0 0 0-2 2v14a2 2 0 0 0 2 2h14a2 2 0 0 0 2-2v-7h-2v7zM14 3v2h3.590l-9.830 9.830 1.410 1.410L19 6.410V10h2V3h-7z'))}${button('close', 'Stop listening and close', CLOSE)}</div>`;
    frame = document.createElement('iframe');
    frame.title = 'LAN Radio';
    frame.allow = 'autoplay; fullscreen; picture-in-picture';
    frame.addEventListener('load', onFrameLoad);
    panel.appendChild(frame);
    pill = document.createElement('div');
    pill.className = 'lanradio-pill';
    pill.hidden = true;
    pill.innerHTML = button('open', 'Show LAN Radio', SVG(ICON) + '<span></span>') + button('close', 'Stop listening and close', CLOSE);
    document.body.append(panel, pill);
    panel.querySelector('.shrink').onclick = shrink;
    panel.querySelector('.browser').onclick = () => { const url = frame.contentWindow.location.href; closePanel(); window.open(url, '_blank', 'noopener'); };
    panel.querySelector('.close').onclick = closePanel;
    pill.querySelector('.open').onclick = () => show();
    pill.querySelector('.close').onclick = closePanel;
  }
  function onFrameLoad() {
    const doc = frame && frame.contentDocument;
    if (!doc || !doc.body) return;
    if (window.NativePlayer) frame.contentWindow.lanRadioApp = { video: appVideo };
    // iPhone app: keep sounding with the screen locked (the app sets this for its own page only).
    if (window.ExpoAppInfo && frame.contentWindow.navigator.audioSession) frame.contentWindow.navigator.audioSession.type = 'playback';
    // Links inside the panel replace the page, so the Back button always means "leave the panel".
    doc.addEventListener('click', ev => {
      const a = ev.target.closest && ev.target.closest('a[href]');
      if (!a || !a.href.startsWith(BASE)) return;
      ev.preventDefault();
      frame.contentWindow.location.replace(a.href);
    });
    doc.addEventListener('keydown', ev => { if (ev.key === 'Escape') shrink(); });
  }
  function show(url) {
    if (!panel) buildPanel();
    const current = frame.getAttribute('src') ? frame.contentWindow.location.href : '';
    // Coming back to a station that's already open must not reload it (the sound would stop).
    if (url && !current.startsWith(url)) {
      if (current) frame.contentWindow.location.replace(url); else frame.src = url;
    }
    if (isOpen()) return;
    void panel.offsetWidth;
    panel.classList.remove('small');
    pill.hidden = true;
    frame.focus();
    history.pushState({ ...history.state, lanradio: true }, '');
  }
  function hide() {
    if (!isOpen()) return;
    panel.classList.add('small');
    const path = frame.contentWindow.location.pathname;
    const s = stations.find(x => new URL(stationUrl(x)).pathname.toLowerCase() === path.toLowerCase());
    pill.hidden = !s;                                   // nothing to keep listening to on the station list
    if (s) pill.querySelector('span').textContent = s.name;
    refresh();                                          // the station may have just started or stopped
  }
  function shrink() {
    if (!isOpen()) return;
    hide();
    if (history.state && history.state.lanradio) history.back();
  }
  function closePanel() {
    if (!panel) return;
    const wasOpen = isOpen();
    if (wasOpen) shrink();
    panel.remove(); pill.remove();
    panel = pill = frame = null;
  }
  // Back button: only leave the panel. Jellyfin would otherwise reload the page underneath.
  window.addEventListener('popstate', ev => {
    if (isOpen() && !(ev.state && ev.state.lanradio)) hide();
  }, true);
  document.addEventListener('click', ev => {
    const a = ev.target.closest && ev.target.closest('.lanradio-card, .lanradio-top');
    if (!a || ev.ctrlKey || ev.metaKey || ev.shiftKey || ev.button) return;
    ev.preventDefault();
    ev.stopPropagation();
    show(a.classList.contains('lanradio-top') && panel ? undefined : a.href);
  }, true);

  // ---------- Jellyfin Android app ----------
  // Its web view has no Media Session API. The app shows its own notification instead, which the page
  // fills in through NativeInterface. Its buttons call window.NavigationHelper.playbackManager, so
  // while the radio has the notification those calls are passed to the station page.
  const COMMANDS = { unpause: 'play', pause: 'pause', stop: 'stop', nextTrack: 'nexttrack', previousTrack: 'previoustrack', rewind: 'seekbackward', fastForward: 'seekforward' };
  const radio = () => { try { return frame && frame.contentWindow.lanRadio; } catch (_) { return null; } };
  let shown = null, theirs = false;                           // what our notification says; Jellyfin has its own up

  const appVideo = {
    play: (itemId, seconds) => window.NativePlayer.loadPlayer(
      JSON.stringify({ ids: [itemId], startIndex: 0, startPositionTicks: Math.round(seconds * 1e7) }),
      JSON.stringify({ maxStreamingBitrateLocal: 120000000, maxStreamingBitrateRemote: 20000000 })),
    seek: seconds => window.NativePlayer.seekMs(Math.round(seconds * 1000)),
    pause: () => window.NativePlayer.pausePlayer(),
    resume: () => window.NativePlayer.resumePlayer(),
    close: () => window.NativePlayer.destroyPlayer(),
  };

  function hookApp() {
    const nav = window.NavigationHelper, shell = window.NativeShell;
    if (nav && !nav.lanRadio && nav.playbackManager) {
      nav.lanRadio = true;
      // On the home page the app's Back button closes the app, so close the panel first.
      const goBack = nav.goBack.bind(nav);
      nav.goBack = () => isOpen() ? shrink() : goBack();
      nav.playbackManager = new Proxy(nav.playbackManager, {
        get(target, name) {
          const r = shown && radio();
          if (r && COMMANDS[name]) return () => r.action(COMMANDS[name], { exact: true });
          if (r && name === 'playPause') return () => { const i = r.info(); r.action(i && i.paused ? 'play' : 'pause', { exact: true }); };
          if (r && name === 'seekMs') return ms => r.action('seekto', { seekTime: ms / 1000 });
          const value = target[name];
          return typeof value === 'function' ? value.bind(target) : value;
        },
      });
    }
    if (shell && !shell.lanRadio && shell.updateMediaSession) {
      shell.lanRadio = true;
      // One notification for both: Jellyfin's own playback wins, and the radio takes it back after.
      const update = shell.updateMediaSession.bind(shell), hide = shell.hideMediaSession.bind(shell);
      shell.updateMediaSession = info => { theirs = true; shown = null; return update(info); };
      shell.hideMediaSession = () => { theirs = false; if (!shown) return hide(); };
    }
  }
  function updateApp() {
    hookApp();
    const r = radio(), i = !theirs && r ? r.info() : null;
    if (!i) {
      if (shown) { shown = null; window.NativeInterface.hideMediaSession(); }
      return;
    }
    const position = Math.round(i.position * 1000), now = Date.now();
    // The notification counts by itself, so only send changes and jumps.
    const key = [i.key, i.title, i.paused, i.canSeek].join('|');
    if (shown && shown.key === key && Math.abs(position - shown.position - (i.paused ? 0 : now - shown.at)) < 2000) return;
    shown = { key, position, at: now };
    window.NativeInterface.updateMediaSession(JSON.stringify({
      action: 'timeupdate', isLocalPlayer: true, itemId: 'lanradio-' + i.key + i.title, title: i.title, artist: i.artist, album: i.album,
      duration: Math.round(i.duration * 1000), position, imageUrl: i.image, canSeek: i.canSeek, isPaused: i.paused,
    }));
  }
  if (window.NativeInterface && window.NativeInterface.updateMediaSession) {
    setInterval(() => { try { updateApp(); } catch (e) { console.warn('[LAN Radio]', e); } }, 1000);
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
