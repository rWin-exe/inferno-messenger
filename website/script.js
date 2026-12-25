/* ==========================================================================
   inferno — the messenger
   Interaktionen & Animationen
   ========================================================================== */
(function () {
  'use strict';

  const reduceMotion = window.matchMedia('(prefers-reduced-motion: reduce)');
  const $ = (selector, scope) => (scope || document).querySelector(selector);
  const $$ = (selector, scope) => Array.from((scope || document).querySelectorAll(selector));

  /* ----------------------------------------------------------------------
     Header: Zustand, Scroll-Fortschritt, Scrollspy
     ---------------------------------------------------------------------- */
  const header = $('.site-header');
  const progress = $('.scroll-progress span');
  const spyLinks = $$('[data-scrollspy]').map((link) => ({
    link,
    section: document.querySelector(link.getAttribute('href'))
  })).filter((item) => item.section);

  let scrollQueued = false;

  function updateScrollUI() {
    const scrollTop = window.scrollY || document.documentElement.scrollTop;
    const scrollable = document.documentElement.scrollHeight - window.innerHeight;

    if (header) {
      header.classList.toggle('is-scrolled', scrollTop > 12);
    }

    if (progress) {
      const ratio = scrollable > 0 ? Math.min(1, Math.max(0, scrollTop / scrollable)) : 0;
      progress.style.transform = 'scaleX(' + ratio + ')';
    }

    let active = null;
    const probe = 180;
    spyLinks.forEach((item) => {
      const rect = item.section.getBoundingClientRect();
      if (rect.top <= probe) active = item;
    });

    spyLinks.forEach((item) => {
      const isActive = item === active;
      item.link.classList.toggle('is-active', isActive);
      if (isActive) {
        item.link.setAttribute('aria-current', 'location');
      } else {
        item.link.removeAttribute('aria-current');
      }
    });

    scrollQueued = false;
  }

  function requestScrollUpdate() {
    if (scrollQueued) return;
    scrollQueued = true;
    window.requestAnimationFrame(updateScrollUI);
  }

  window.addEventListener('scroll', requestScrollUpdate, { passive: true });
  window.addEventListener('resize', requestScrollUpdate);
  updateScrollUI();

  /* ----------------------------------------------------------------------
     Mobile Navigation
     ---------------------------------------------------------------------- */
  const nav = $('#site-nav');
  const navToggle = $('.nav-toggle');
  const navBackdrop = $('.nav-backdrop');
  const mobileQuery = window.matchMedia('(max-width: 980px)');
  const pageMain = $('main');
  const pageFooter = $('.site-footer');
  let navOpen = false;
  let backdropTimer = null;

  function lockBody(lock) {
    document.body.classList.toggle('is-locked', lock);
  }

  function setPageInert(inert) {
    [pageMain, pageFooter].forEach((element) => {
      if (!element) return;
      if (inert) {
        element.setAttribute('inert', '');
      } else {
        element.removeAttribute('inert');
      }
    });
  }

  function openNav() {
    if (!nav || !navToggle) return;
    navOpen = true;
    clearTimeout(backdropTimer);
    nav.classList.add('is-open');
    navToggle.setAttribute('aria-expanded', 'true');
    navToggle.setAttribute('aria-label', 'Menü schließen');
    header.classList.add('is-open');
    lockBody(true);
    setPageInert(true);

    if (navBackdrop) {
      navBackdrop.hidden = false;
      window.requestAnimationFrame(() => navBackdrop.classList.add('is-visible'));
    }

    const firstLink = nav.querySelector('a');
    if (firstLink) {
      window.setTimeout(() => {
        if (navOpen) firstLink.focus({ preventScroll: true });
      }, 90);
    }
  }

  function closeNav() {
    if (!nav || !navToggle) return;
    navOpen = false;
    nav.classList.remove('is-open');
    navToggle.setAttribute('aria-expanded', 'false');
    navToggle.setAttribute('aria-label', 'Menü öffnen');
    header.classList.remove('is-open');
    lockBody(false);
    setPageInert(false);

    if (navBackdrop) {
      navBackdrop.classList.remove('is-visible');
      backdropTimer = window.setTimeout(() => {
        if (!navOpen) navBackdrop.hidden = true;
      }, 300);
    }
  }

  if (navToggle) {
    navToggle.addEventListener('click', () => {
      if (navOpen) {
        closeNav();
      } else {
        openNav();
      }
    });
  }

  if (navBackdrop) {
    navBackdrop.addEventListener('click', closeNav);
  }

  if (nav) {
    $$('a', nav).forEach((link) => {
      link.addEventListener('click', () => {
        if (navOpen) closeNav();
      });
    });
  }

  document.addEventListener('keydown', (event) => {
    if (event.key === 'Escape' && navOpen) {
      closeNav();
      if (navToggle) navToggle.focus();
    }
  });

  mobileQuery.addEventListener('change', (event) => {
    if (!event.matches && navOpen) closeNav();
  });

  /* ----------------------------------------------------------------------
     Reveal on scroll
     ---------------------------------------------------------------------- */
  const revealItems = $$('.reveal');

  function showAllReveal() {
    revealItems.forEach((item) => item.classList.add('in'));
  }

  if (reduceMotion.matches || !('IntersectionObserver' in window)) {
    showAllReveal();
  } else {
    const revealObserver = new IntersectionObserver((entries) => {
      entries.forEach((entry) => {
        if (entry.isIntersecting) {
          entry.target.classList.add('in');
          revealObserver.unobserve(entry.target);
        }
      });
    }, {
      threshold: 0.12,
      rootMargin: '0px 0px -8% 0px'
    });

    revealItems.forEach((item) => revealObserver.observe(item));
  }

  /* ----------------------------------------------------------------------
     Zähler im Zahlen-Streifen
     ---------------------------------------------------------------------- */
  const counters = $$('[data-count]');

  function animateCounter(element) {
    const target = Number(element.dataset.count);
    if (!Number.isFinite(target)) return;
    if (target === 0 || reduceMotion.matches) {
      element.textContent = String(target);
      return;
    }

    const duration = 1300;
    const start = performance.now();

    function frame(now) {
      const progressValue = Math.min(1, (now - start) / duration);
      const eased = 1 - Math.pow(1 - progressValue, 3);
      element.textContent = String(Math.round(target * eased));
      if (progressValue < 1) {
        window.requestAnimationFrame(frame);
      }
    }

    element.textContent = '0';
    window.requestAnimationFrame(frame);
  }

  if (counters.length) {
    if (!('IntersectionObserver' in window) || reduceMotion.matches) {
      counters.forEach((counter) => {
        counter.textContent = counter.dataset.count;
      });
    } else {
      const counterObserver = new IntersectionObserver((entries) => {
        entries.forEach((entry) => {
          if (entry.isIntersecting) {
            animateCounter(entry.target);
            counterObserver.unobserve(entry.target);
          }
        });
      }, { threshold: 0.6 });

      counters.forEach((counter) => counterObserver.observe(counter));
    }
  }

  /* ----------------------------------------------------------------------
     Galerie: Filter
     ---------------------------------------------------------------------- */
  const galleryGrid = $('#gallery-grid');
  const shots = $$('.shot', galleryGrid || document);
  const filterButtons = $$('.filter');

  function visibleShots() {
    return shots.filter((shot) => !shot.classList.contains('is-hidden'));
  }

  filterButtons.forEach((button) => {
    button.addEventListener('click', () => {
      const category = button.dataset.filter;

      filterButtons.forEach((other) => {
        const active = other === button;
        other.classList.toggle('is-active', active);
        other.setAttribute('aria-pressed', String(active));
      });

      shots.forEach((shot) => {
        const show = category === 'all' || shot.dataset.category === category;
        shot.classList.toggle('is-hidden', !show);
        shot.classList.remove('is-entering');
        if (show) {
          // Reflow erzwingen, damit die Einblend-Animation erneut läuft.
          void shot.offsetWidth;
          shot.classList.add('is-entering');
        }
      });
    });
  });

  /* ----------------------------------------------------------------------
     Galerie: Lightbox
     ---------------------------------------------------------------------- */
  const lightbox = $('#lightbox');
  const lightboxImage = $('#lightbox-img');
  const lightboxCat = $('#lightbox-cat');
  const lightboxTitle = $('#lightbox-title');
  const lightboxDesc = $('#lightbox-desc');
  const lightboxCount = $('#lightbox-count');
  const lightboxClose = $('.lightbox-close');
  const lightboxPrev = $('.lightbox-prev');
  const lightboxNext = $('.lightbox-next');
  let currentShot = -1;
  let lastFocused = null;

  function renderLightbox() {
    const list = visibleShots();
    if (!list.length || currentShot < 0) return;
    const shot = list[currentShot % list.length];
    const image = $('img', shot);

    lightboxImage.src = shot.dataset.src;
    lightboxImage.alt = image ? image.alt : (shot.dataset.title || '');
    lightboxCat.textContent = shot.dataset.categoryLabel || (function () {
      const cat = $('.shot-cat', shot);
      return cat ? cat.textContent : '';
    })();
    lightboxTitle.innerHTML = shot.dataset.title || '';
    lightboxDesc.textContent = shot.dataset.caption || '';
    lightboxCount.textContent = (currentShot + 1) + ' / ' + list.length;
  }

  function openLightbox(index) {
    if (!lightbox || !lightboxImage) return;
    const list = visibleShots();
    if (!list.length) return;
    currentShot = index;
    lastFocused = document.activeElement;
    renderLightbox();
    lockBody(true);

    if (typeof lightbox.showModal === 'function') {
      lightbox.showModal();
    } else {
      lightbox.setAttribute('open', '');
    }

    window.requestAnimationFrame(() => {
      if (lightboxClose) lightboxClose.focus();
    });
  }

  function closeLightbox() {
    if (!lightbox || !lightbox.hasAttribute('open')) return;
    if (typeof lightbox.close === 'function') {
      lightbox.close();
    } else {
      lightbox.removeAttribute('open');
      lockBody(false);
      if (lastFocused) lastFocused.focus({ preventScroll: true });
    }
  }

  function stepLightbox(direction) {
    const list = visibleShots();
    if (!list.length) return;
    currentShot = (currentShot + direction + list.length) % list.length;
    renderLightbox();
  }

  shots.forEach((shot) => {
    shot.addEventListener('click', () => {
      const list = visibleShots();
      openLightbox(list.indexOf(shot));
    });
  });

  if (lightboxClose) lightboxClose.addEventListener('click', closeLightbox);
  if (lightboxPrev) lightboxPrev.addEventListener('click', () => stepLightbox(-1));
  if (lightboxNext) lightboxNext.addEventListener('click', () => stepLightbox(1));

  if (lightbox) {
    lightbox.addEventListener('click', (event) => {
      if (event.target === lightbox) closeLightbox();
    });

    lightbox.addEventListener('keydown', (event) => {
      if (event.key === 'ArrowLeft') {
        event.preventDefault();
        stepLightbox(-1);
      } else if (event.key === 'ArrowRight') {
        event.preventDefault();
        stepLightbox(1);
      }
    });

    lightbox.addEventListener('close', () => {
      lockBody(false);
      if (lastFocused && typeof lastFocused.focus === 'function') {
        lastFocused.focus({ preventScroll: true });
      }
      lightboxImage.removeAttribute('src');
    });
  }

  /* ----------------------------------------------------------------------
     Tabs: Feature-Matrix & Schnellstart
     ---------------------------------------------------------------------- */
  $$('.js-tabs').forEach((tabList) => {
    const tabs = $$('[role="tab"]', tabList);
    if (!tabs.length) return;

    function selectTab(tab, moveFocus) {
      tabs.forEach((item) => {
        const selected = item === tab;
        item.setAttribute('aria-selected', String(selected));
        item.tabIndex = selected ? 0 : -1;
        item.classList.toggle('is-active', selected);

        const panel = document.getElementById(item.getAttribute('aria-controls'));
        if (panel) {
          panel.hidden = !selected;
          panel.classList.toggle('is-active', selected);
        }
      });

      if (moveFocus) tab.focus();
    }

    tabs.forEach((tab, index) => {
      tab.addEventListener('click', () => selectTab(tab, false));
      tab.addEventListener('keydown', (event) => {
        if (!['ArrowRight', 'ArrowLeft', 'Home', 'End'].includes(event.key)) return;
        event.preventDefault();

        let nextIndex;
        if (event.key === 'Home') {
          nextIndex = 0;
        } else if (event.key === 'End') {
          nextIndex = tabs.length - 1;
        } else {
          const direction = event.key === 'ArrowRight' ? 1 : -1;
          nextIndex = (index + direction + tabs.length) % tabs.length;
        }

        selectTab(tabs[nextIndex], true);
      });
    });
  });

  /* ----------------------------------------------------------------------
     Schnellstart: Kopieren
     ---------------------------------------------------------------------- */
  $$('.copy-btn').forEach((button) => {
    button.addEventListener('click', async () => {
      const target = document.getElementById(button.dataset.copyTarget);
      if (!target) return;
      const text = target.innerText;

      try {
        if (navigator.clipboard && window.isSecureContext) {
          await navigator.clipboard.writeText(text);
        } else {
          throw new Error('Clipboard API nicht verfügbar');
        }
      } catch (error) {
        const area = document.createElement('textarea');
        area.value = text;
        area.setAttribute('readonly', '');
        area.style.position = 'fixed';
        area.style.opacity = '0';
        document.body.appendChild(area);
        area.select();
        try {
          document.execCommand('copy');
        } catch (fallbackError) {
          // Kein Kopieren möglich – Button bleibt einfach unverändert.
        }
        document.body.removeChild(area);
      }

      const original = button.innerHTML;
      button.classList.add('is-copied');
      button.textContent = 'Kopiert';
      window.setTimeout(() => {
        button.classList.remove('is-copied');
        button.innerHTML = original;
      }, 1800);
    });
  });

  /* ----------------------------------------------------------------------
     Hero-Screenshot: echtes dunkles und helles Design
     ---------------------------------------------------------------------- */
  const heroShot = $('#hero-shot');
  const heroTheme = $('.hero-theme');
  const appWindow = $('.app-window');
  const heroDarkSrc = 'assets/img/voice.webp';
  const heroLightSrc = 'assets/img/light.webp';
  const heroDarkAlt = 'Inferno am Desktop: die Lobby mit Chat, Voice-Karte und Mitgliederliste';
  const heroLightAlt = 'Inferno im hellen Design: die Lobby mit Chat und Mitgliederliste';

  if (heroShot && heroTheme) {
    let heroIsLight = false;
    let lightPreloaded = false;
    let swapToken = 0;

    const preloadHeroLight = () => {
      if (lightPreloaded) return;
      lightPreloaded = true;
      const loader = new Image();
      loader.src = heroLightSrc;
    };

    // Erst nach dem ersten Rendern vorladen, damit die Startseite leicht bleibt.
    window.setTimeout(preloadHeroLight, 4500);
    heroTheme.addEventListener('mouseenter', preloadHeroLight, { once: true });
    heroTheme.addEventListener('focus', preloadHeroLight, { once: true });

    heroTheme.addEventListener('click', () => {
      heroIsLight = !heroIsLight;
      const token = ++swapToken;

      heroTheme.setAttribute('aria-pressed', String(heroIsLight));
      heroTheme.setAttribute('aria-label', heroIsLight ? 'Dunkles Design zeigen' : 'Helles Design zeigen');
      heroTheme.title = heroIsLight ? 'Dunkles Design zeigen' : 'Helles Design zeigen';

      if (appWindow) appWindow.classList.toggle('is-light', heroIsLight);

      const targetSrc = heroIsLight ? heroLightSrc : heroDarkSrc;
      const targetAlt = heroIsLight ? heroLightAlt : heroDarkAlt;
      heroShot.classList.add('is-switching');

      let settled = false;
      const finishSwap = () => {
        if (settled || token !== swapToken) return;
        settled = true;
        heroShot.src = targetSrc;
        heroShot.alt = targetAlt;

        const clearSwitching = () => heroShot.classList.remove('is-switching');
        if (heroShot.decode) {
          heroShot.decode().then(clearSwitching).catch(clearSwitching);
        } else {
          clearSwitching();
        }
      };

      const loader = new Image();
      loader.onload = finishSwap;
      loader.onerror = finishSwap;
      loader.src = targetSrc;
      window.setTimeout(finishSwap, 1800);
    });
  }

  /* ----------------------------------------------------------------------
     Glut-Partikel im Hero
     ---------------------------------------------------------------------- */
  const canvas = $('#embers');

  if (canvas && !reduceMotion.matches) {
    const context = canvas.getContext('2d');
    const hero = $('.hero');
    let width = 0;
    let height = 0;
    let dpr = Math.min(window.devicePixelRatio || 1, 1.6);
    let particles = [];
    let animationFrame = null;
    let lastTime = 0;
    let isVisible = true;

    // Vorgerenderter Glut-Punkt (deutlich günstiger als ein Gradient pro Frame).
    const sprite = document.createElement('canvas');
    sprite.width = 64;
    sprite.height = 64;
    const spriteCtx = sprite.getContext('2d');
    const gradient = spriteCtx.createRadialGradient(32, 32, 0, 32, 32, 32);
    gradient.addColorStop(0, 'rgba(255, 226, 180, 1)');
    gradient.addColorStop(0.24, 'rgba(255, 160, 80, 0.9)');
    gradient.addColorStop(0.55, 'rgba(255, 82, 32, 0.35)');
    gradient.addColorStop(1, 'rgba(255, 60, 20, 0)');
    spriteCtx.fillStyle = gradient;
    spriteCtx.fillRect(0, 0, 64, 64);

    function particleCount() {
      return window.innerWidth < 720 ? 12 : 24;
    }

    function resetParticle(particle, initial) {
      particle.x = Math.random() * width;
      particle.y = initial ? Math.random() * height : height + 20 + Math.random() * 60;
      particle.size = 1 + Math.random() * 3.4;
      particle.speed = 14 + Math.random() * 30;
      particle.drift = (Math.random() - 0.5) * 9;
      particle.phase = Math.random() * Math.PI * 2;
      particle.alpha = 0.18 + Math.random() * 0.5;
    }

    function resizeCanvas() {
      if (!hero) return;
      width = hero.clientWidth;
      height = hero.clientHeight;
      dpr = Math.min(window.devicePixelRatio || 1, 1.6);
      canvas.width = Math.floor(width * dpr);
      canvas.height = Math.floor(height * dpr);
      canvas.style.width = width + 'px';
      canvas.style.height = height + 'px';
      context.setTransform(dpr, 0, 0, dpr, 0, 0);

      const count = particleCount();
      if (particles.length > count) {
        particles = particles.slice(0, count);
      }
      while (particles.length < count) {
        const particle = {};
        resetParticle(particle, true);
        particles.push(particle);
      }
    }

    function draw(now) {
      if (!lastTime) lastTime = now;
      const elapsed = now - lastTime;

      // Die Glut läuft bewusst mit ~30 fps; das reicht visuell und spart CPU.
      if (elapsed < 30) {
        animationFrame = window.requestAnimationFrame(draw);
        return;
      }

      const delta = Math.min(48, elapsed) / 1000;
      lastTime = now;

      context.clearRect(0, 0, width, height);
      context.globalCompositeOperation = 'lighter';

      particles.forEach((particle) => {
        particle.phase += delta * 1.6;
        particle.y -= particle.speed * delta;
        particle.x += Math.sin(particle.phase) * particle.drift * delta;

        if (particle.y < -30) {
          resetParticle(particle, false);
        }

        const flicker = 0.72 + Math.sin(particle.phase * 1.7) * 0.28;
        const size = particle.size * 7;
        context.globalAlpha = Math.max(0, particle.alpha * flicker);
        context.drawImage(sprite, particle.x - size / 2, particle.y - size / 2, size, size);
      });

      context.globalAlpha = 1;
      context.globalCompositeOperation = 'source-over';
      animationFrame = window.requestAnimationFrame(draw);
    }

    function startEmbers() {
      if (animationFrame !== null || !isVisible) return;
      lastTime = 0;
      animationFrame = window.requestAnimationFrame(draw);
    }

    function stopEmbers() {
      if (animationFrame === null) return;
      window.cancelAnimationFrame(animationFrame);
      animationFrame = null;
    }

    resizeCanvas();
    startEmbers();

    window.addEventListener('resize', resizeCanvas, { passive: true });

    document.addEventListener('visibilitychange', () => {
      if (document.hidden) {
        stopEmbers();
      } else {
        startEmbers();
      }
    });

    if ('IntersectionObserver' in window && hero) {
      const heroObserver = new IntersectionObserver((entries) => {
        entries.forEach((entry) => {
          isVisible = entry.isIntersecting;
          if (isVisible) {
            startEmbers();
          } else {
            stopEmbers();
          }
        });
      }, { threshold: 0 });
      heroObserver.observe(hero);
    }
  }

  /* ----------------------------------------------------------------------
     Reduzierte Bewegung nachträglich respektieren
     ---------------------------------------------------------------------- */
  function handleMotionPreference() {
    if (reduceMotion.matches) {
      showAllReveal();
    }
  }

  if (typeof reduceMotion.addEventListener === 'function') {
    reduceMotion.addEventListener('change', handleMotionPreference);
  }

  // Erst wenn die komplette Initialisierung durch ist, den Inline-Fallback
  // deaktivieren. So bleiben Inhalte auch bei einem späteren Fehler sichtbar.
  window.__infernoReady = true;
  if (window.__infernoFallback) window.clearTimeout(window.__infernoFallback);
})();
