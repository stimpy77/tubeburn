/*
 * TubeBurn WebExport runtime.
 * State machine: menu | playback
 * Data: window.__tubeburn_data (inlined by TemplateEmitter).
 *
 * All DOM mutation uses createElement/textContent; no innerHTML with dynamic content.
 */
(function () {
  'use strict';

  const data = window.__tubeburn_data;
  if (!data) {
    const notice = document.createElement('div');
    notice.className = 'noscript-notice';
    notice.textContent = 'Missing __tubeburn_data.';
    document.body.appendChild(notice);
    return;
  }

  const YT_END_PLAY_NEXT = 'PlayNextVideo';   // matches TitleEndBehavior enum
  const CANVAS_W = data.canvasWidth || 1280;
  const CANVAS_H = data.canvasHeight || 720;

  /** @type {'menu'|'playback'} */
  let mode = 'menu';
  let currentSectionIndex = data.isMultiChannel ? -1 : 0;  // -1 = on L1
  let currentPageIndex = 0;
  let focusedButtonIndex = 0;
  let lastVisitedSectionIndex = 0;  // for chrome "Menu" button
  const lastFocusedButtonIdBySection = new Map();

  // Playback state
  let ytPlayer = null;
  let ytPlayerReady = false;
  let currentVideoIndex = -1;
  let pendingVideoOnPlayerReady = null;

  const elMenuLayer = document.getElementById('menu-layer');
  const elPlayerLayer = document.getElementById('player-layer');
  const elBreadcrumb = document.querySelector('[data-test-id="breadcrumb"]');
  const elStage = document.getElementById('stage');
  const elNextOverlay = document.getElementById('next-overlay');

  // ========================= Banner brightness (adaptive text color) ========================= //

  /*
   * Ports SkiaMenuRenderer.IsDarkImage. Samples the banner image at low res and
   * computes perceived luminance (0.299R + 0.587G + 0.114B). Result: dark
   * banners → black overlay + white text; light banners → white overlay + dark
   * text. Cached per URL; applied via [data-dark] attribute which CSS reads.
   */
  const brightnessCache = new Map();

  async function detectBrightnessAndApply(btnEl, url) {
    let isDark;
    if (brightnessCache.has(url)) {
      isDark = brightnessCache.get(url);
    } else {
      try {
        const img = new Image();
        img.src = url;
        await img.decode();
        const c = document.createElement('canvas');
        c.width = 16; c.height = 9;
        const ctx = c.getContext('2d');
        ctx.drawImage(img, 0, 0, 16, 9);
        const data = ctx.getImageData(0, 0, 16, 9).data;
        let sum = 0;
        for (let i = 0; i < data.length; i += 4) {
          sum += 0.299 * data[i] + 0.587 * data[i + 1] + 0.114 * data[i + 2];
        }
        isDark = (sum / (16 * 9)) < 128;
      } catch (_) {
        isDark = true; // default: dark → white text (safest for unknown banners)
      }
      brightnessCache.set(url, isDark);
    }
    btnEl.setAttribute('data-dark', isDark ? 'true' : 'false');
  }

  // ========================= DOM helpers ========================= //

  function clearChildren(node) {
    while (node.firstChild) node.removeChild(node.firstChild);
  }

  function el(tag, props) {
    const node = document.createElement(tag);
    if (props) {
      for (const key in props) {
        if (key === 'style' && typeof props[key] === 'object') {
          Object.assign(node.style, props[key]);
        } else if (key === 'dataset' && typeof props[key] === 'object') {
          Object.assign(node.dataset, props[key]);
        } else if (key === 'className') {
          node.className = props[key];
        } else if (key === 'text') {
          node.textContent = props[key];
        } else if (key === 'attrs' && typeof props[key] === 'object') {
          for (const a in props[key]) node.setAttribute(a, props[key][a]);
        } else {
          node[key] = props[key];
        }
      }
    }
    return node;
  }

  // ========================= Render ========================= //

  function renderCurrentMenu() {
    clearChildren(elMenuLayer);
    const page = getCurrentPage();
    if (!page) return;

    const pageEl = el('div', {
      className: `menu-page menu-page--${page.type}`,
      dataset: { testId: `menu-page-${page.type}` },
      attrs: { role: 'menu' },
    });

    // L2 banner + overlay
    if (page.type === 'videoSelect') {
      const section = data.sections[currentSectionIndex];
      if (section && section.bannerPath) {
        pageEl.appendChild(el('div', {
          className: 'page-banner',
          style: { backgroundImage: `url("${section.bannerPath}")` },
        }));
      }
      pageEl.appendChild(el('div', { className: 'page-overlay' }));
    }

    // Header text
    pageEl.appendChild(el('div', { className: 'page-header', text: getHeaderText(page) }));

    // Buttons
    page.buttons.forEach((btn, index) => {
      const btnEl = el('button', {
        type: 'button',
        className: isNavButton(btn) ? 'mbtn mbtn--nav' : 'mbtn',
        attrs: { role: 'menuitem' },
        dataset: { testId: `btn-${btn.id}`, buttonIndex: String(index) },
        style: {
          left: pct(btn.x, CANVAS_W),
          top: pct(btn.y, CANVAS_H),
          width: pct(btn.w, CANVAS_W),
          height: pct(btn.h, CANVAS_H),
        },
      });

      if (page.type === 'channelSelect') {
        // L1: banner fills the row, semi-transparent overlay adapts to brightness,
        // then a small circle avatar on the left, then text on top.
        if (btn.bannerPath) {
          btnEl.appendChild(el('span', {
            className: 'mbtn-banner',
            style: { backgroundImage: `url("${btn.bannerPath}")` },
          }));
        }
        btnEl.appendChild(el('span', { className: 'mbtn-overlay' }));
        if (btn.thumbPath) {
          btnEl.appendChild(el('span', {
            className: 'mbtn-avatar',
            style: { backgroundImage: `url("${btn.thumbPath}")` },
          }));
        }
        if (btn.bannerPath) detectBrightnessAndApply(btnEl, btn.bannerPath);
      } else if (btn.thumbPath) {
        btnEl.appendChild(el('span', {
          className: 'mbtn-thumb',
          style: { backgroundImage: `url("${btn.thumbPath}")` },
        }));
      }

      btnEl.appendChild(el('span', { className: 'mbtn-label', text: btn.label }));

      btnEl.addEventListener('click', () => activateButton(index));
      btnEl.addEventListener('mouseenter', () => setFocused(index, { scroll: false }));
      pageEl.appendChild(btnEl);
    });

    elMenuLayer.appendChild(pageEl);

    // Restore focus
    const savedId = lastFocusedButtonIdBySection.get(currentSectionIndex + ':' + currentPageIndex);
    focusedButtonIndex = 0;
    if (savedId) {
      const idx = page.buttons.findIndex(b => b.id === savedId);
      if (idx >= 0) focusedButtonIndex = idx;
    }
    setFocused(focusedButtonIndex, { scroll: true });
    updateBreadcrumb();
    updateTitle();
    updateRemoteButtons();
  }

  function getCurrentPage() {
    if (currentSectionIndex === -1) return (data.channelSelectPages || [])[currentPageIndex] || null;
    const section = data.sections[currentSectionIndex];
    if (!section) return null;
    return section.pages[currentPageIndex] || null;
  }

  function getHeaderText(page) {
    if (page.type === 'channelSelect') return data.menuTitle || data.projectName;
    const section = data.sections[currentSectionIndex];
    return section ? section.displayName : '';
  }

  function isNavButton(btn) {
    return btn.id.startsWith('prev-') || btn.id.startsWith('next-') || btn.id.startsWith('back-');
  }

  function pct(value, total) { return (value / total * 100).toFixed(3) + '%'; }

  // ========================= Focus / keyboard ========================= //

  function setFocused(index, opts) {
    const page = getCurrentPage();
    if (!page || index < 0 || index >= page.buttons.length) return;
    focusedButtonIndex = index;

    const btnEls = elMenuLayer.querySelectorAll('.mbtn');
    btnEls.forEach((node, i) => {
      if (i === index) {
        node.setAttribute('aria-current', 'true');
        if (opts && opts.scroll) node.focus({ preventScroll: true });
      } else {
        node.removeAttribute('aria-current');
      }
    });

    const btn = page.buttons[index];
    if (btn) lastFocusedButtonIdBySection.set(currentSectionIndex + ':' + currentPageIndex, btn.id);
  }

  function moveFocus(direction) {
    const page = getCurrentPage();
    if (!page) return;
    const btn = page.buttons[focusedButtonIndex];
    if (!btn) return;
    const target = btn.nav[direction];
    if (target >= 0 && target < page.buttons.length && target !== focusedButtonIndex) {
      setFocused(target, { scroll: true });
    }
  }

  function activateButton(index) {
    const page = getCurrentPage();
    if (!page) return;
    const btn = page.buttons[index];
    if (!btn) return;
    setFocused(index, { scroll: false });
    dispatchAction(btn.action);
  }

  function dispatchAction(action) {
    switch (action.kind) {
      case 'navSection': navigateToSection(action.section, action.page); break;
      case 'navTop': navigateToTop(); break;
      case 'navTopPage': navigateToTop(action.page); break;
      case 'playVideo': playVideo(action.videoIndex); break;
    }
  }

  // ========================= Navigation ========================= //

  function navigateToTop(pageIndex) {
    if (!data.isMultiChannel) return;  // no L1 exists
    exitPlayback();
    currentSectionIndex = -1;
    var maxPage = (data.channelSelectPages || []).length - 1;
    currentPageIndex = Math.max(0, Math.min(pageIndex || 0, maxPage));
    renderCurrentMenu();
  }

  function navigateToSection(sectionIndex, pageIndex) {
    if (sectionIndex < 0 || sectionIndex >= data.sections.length) return;
    exitPlayback();
    currentSectionIndex = sectionIndex;
    currentPageIndex = Math.max(0, Math.min(pageIndex, data.sections[sectionIndex].pages.length - 1));
    lastVisitedSectionIndex = sectionIndex;
    renderCurrentMenu();
  }

  function navigateToCurrentSectionMenu() {
    // Chrome "Menu" button: go to L2 page 1 of the current (or last-visited) section.
    const target = currentSectionIndex >= 0 ? currentSectionIndex : lastVisitedSectionIndex;
    if (target < 0 || target >= data.sections.length) return;
    navigateToSection(target, 0);
  }

  // ========================= Playback ========================= //

  function playVideo(videoIndex) {
    const section = data.sections[currentSectionIndex];
    if (!section) return;
    const video = section.videos[videoIndex];
    if (!video) return;

    currentVideoIndex = videoIndex;
    mode = 'playback';

    elPlayerLayer.hidden = false;
    elMenuLayer.hidden = true;
    elMenuLayer.setAttribute('aria-hidden', 'true');
    elNextOverlay.hidden = false;
    scheduleNextOverlayHint();
    updateBreadcrumb();
    updateTitle();

    if (!video.videoId) {
      showUnavailableCard(video, 'No YouTube ID could be extracted from URL.');
      return;
    }
    mountYtPlayer(video.videoId);
  }

  function mountYtPlayer(videoId) {
    clearChildren(elPlayerLayer);
    elPlayerLayer.appendChild(el('div', { id: 'yt-player' }));
    ytPlayerReady = false;

    if (typeof YT === 'undefined' || !YT.Player) {
      pendingVideoOnPlayerReady = videoId;
      return;
    }

    ytPlayer = new YT.Player('yt-player', {
      videoId,
      playerVars: {
        autoplay: 1, rel: 0, modestbranding: 1, playsinline: 1, iv_load_policy: 3,
      },
      events: {
        onReady: () => {
          ytPlayerReady = true;
          try { ytPlayer.playVideo(); } catch (_) {}
        },
        onStateChange: (ev) => {
          if (ev.data === YT.PlayerState.ENDED) onVideoEnded();
        },
        onError: (ev) => {
          const section = data.sections[currentSectionIndex];
          const video = section ? section.videos[currentVideoIndex] : null;
          if (video) showUnavailableCard(video, `YouTube error ${ev.data}. Embedding may be disabled.`);
        },
      },
    });
  }

  window.onYouTubeIframeAPIReady = function () {
    if (pendingVideoOnPlayerReady) {
      const id = pendingVideoOnPlayerReady;
      pendingVideoOnPlayerReady = null;
      mountYtPlayer(id);
    }
  };

  function onVideoEnded() {
    // Guard against late YT callbacks arriving after exitPlayback cleared state.
    if (currentVideoIndex < 0) return;
    const section = data.sections[currentSectionIndex];
    if (!section) { navigateToCurrentSectionMenu(); return; }
    const isLast = currentVideoIndex >= section.videos.length - 1;

    // End-of-LAST-video-in-section: always return to L2 page 1 (matches DVD).
    if (isLast) { navigateToSection(currentSectionIndex, 0); return; }

    // Mid-playlist: honor EndOfVideoAction.
    if (data.endOfVideoAction === YT_END_PLAY_NEXT) {
      playVideo(currentVideoIndex + 1);
    } else {
      navigateToSection(currentSectionIndex, 0);
    }
  }

  function onNextChapterRequested() {
    if (currentVideoIndex < 0) return;
    const section = data.sections[currentSectionIndex];
    if (!section) return;
    const isLast = currentVideoIndex >= section.videos.length - 1;
    if (isLast) { navigateToSection(currentSectionIndex, 0); return; }
    if (data.nextChapterAction === YT_END_PLAY_NEXT) {
      playVideo(currentVideoIndex + 1);
    } else {
      navigateToSection(currentSectionIndex, 0);
    }
  }

  function exitPlayback() {
    if (mode !== 'playback') return;
    mode = 'menu';
    elPlayerLayer.hidden = true;
    clearChildren(elPlayerLayer);
    elMenuLayer.hidden = false;
    elMenuLayer.removeAttribute('aria-hidden');
    elNextOverlay.hidden = true;
    elNextOverlay.dataset.visible = 'false';
    ytPlayer = null;
    ytPlayerReady = false;
    currentVideoIndex = -1;
  }

  function showUnavailableCard(video, reason) {
    clearChildren(elPlayerLayer);
    const card = el('div', { className: 'unavailable-card' });
    card.appendChild(el('div', { className: 'unavailable-title', text: 'Video Unavailable' }));
    card.appendChild(el('div', { className: 'unavailable-subtitle', text: video.title }));
    card.appendChild(el('div', { className: 'unavailable-reason', text: reason }));
    const link = el('a', {
      className: 'unavailable-link', text: 'Open on YouTube',
      href: video.url, target: '_blank', rel: 'noopener',
    });
    card.appendChild(link);
    elPlayerLayer.appendChild(card);
  }

  let nextOverlayTimer = 0;
  function scheduleNextOverlayHint() {
    elNextOverlay.dataset.visible = 'true';
    window.clearTimeout(nextOverlayTimer);
    nextOverlayTimer = window.setTimeout(() => {
      elNextOverlay.dataset.visible = 'false';
    }, 3200);
  }

  // ========================= Breadcrumb + title ========================= //

  function updateBreadcrumb() {
    const parts = [];
    if (data.isMultiChannel) parts.push('Top Menu');
    if (mode === 'playback') {
      const section = data.sections[currentSectionIndex];
      if (section) {
        parts.push(section.displayName);
        const video = section.videos[currentVideoIndex];
        if (video) parts.push(video.title);
      }
    } else if (currentSectionIndex >= 0) {
      const section = data.sections[currentSectionIndex];
      if (section) {
        parts.push(section.displayName);
        if (section.pages.length > 1) parts.push(`Page ${currentPageIndex + 1} of ${section.pages.length}`);
      }
    }
    elBreadcrumb.textContent = parts.join(' › ');
    elBreadcrumb.title = elBreadcrumb.textContent;
  }

  function updateTitle() {
    if (mode === 'playback') {
      const section = data.sections[currentSectionIndex];
      const video = section ? section.videos[currentVideoIndex] : null;
      if (video && section) { document.title = `${video.title} — ${section.displayName}`; return; }
    }
    if (currentSectionIndex >= 0) {
      const section = data.sections[currentSectionIndex];
      if (section) { document.title = section.displayName; return; }
    }
    document.title = data.menuTitle || data.projectName || 'TubeBurn';
  }

  function updateRemoteButtons() {
    const topBtn = document.querySelector('[data-action="top-menu"]');
    if (topBtn) topBtn.disabled = !data.isMultiChannel;
  }

  // ========================= Keyboard + chrome ========================= //

  function onKeyDown(ev) {
    const t = ev.target;
    if (t && (t.isContentEditable || /^(input|textarea|select)$/i.test(t.tagName))) return;

    const k = ev.key;
    if (k === 't' || k === 'T' || k === 'Home') { ev.preventDefault(); navigateToTop(); return; }
    if (k === 'f' || k === 'F') { ev.preventDefault(); toggleFullscreen(); return; }

    if (mode === 'playback') {
      if (k === 'Escape' || k === 'm' || k === 'M') { ev.preventDefault(); navigateToCurrentSectionMenu(); return; }
      if (k === 'n' || k === 'N') { ev.preventDefault(); onNextChapterRequested(); return; }
      return;
    }

    if (k === 'm' || k === 'M') { ev.preventDefault(); navigateToCurrentSectionMenu(); return; }
    switch (k) {
      case 'ArrowUp': ev.preventDefault(); moveFocus('up'); break;
      case 'ArrowDown': ev.preventDefault(); moveFocus('down'); break;
      case 'ArrowLeft': ev.preventDefault(); moveFocus('left'); break;
      case 'ArrowRight': ev.preventDefault(); moveFocus('right'); break;
      case 'Enter':
      case ' ': ev.preventDefault(); activateButton(focusedButtonIndex); break;
    }
  }

  function onChromeClick(ev) {
    const btn = ev.target.closest('[data-action]');
    if (!btn || btn.disabled) return;
    switch (btn.dataset.action) {
      case 'top-menu': navigateToTop(); break;
      case 'menu': navigateToCurrentSectionMenu(); break;
      case 'fullscreen': toggleFullscreen(); break;
    }
  }

  function toggleFullscreen() {
    if (!document.fullscreenElement) {
      if (elStage.requestFullscreen) elStage.requestFullscreen().catch(() => {});
    } else {
      if (document.exitFullscreen) document.exitFullscreen();
    }
  }

  // ========================= Boot ========================= //

  document.addEventListener('keydown', onKeyDown);
  document.querySelector('.remote')?.addEventListener('click', onChromeClick);
  elNextOverlay.addEventListener('click', (ev) => { ev.preventDefault(); onNextChapterRequested(); });
  elStage.addEventListener('mousemove', scheduleNextOverlayHint);

  document.addEventListener('fullscreenchange', () => {
    if (!document.fullscreenElement && mode === 'menu') {
      setFocused(focusedButtonIndex, { scroll: true });
    }
  });

  renderCurrentMenu();
})();
