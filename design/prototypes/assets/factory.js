// Factory UI prototype behaviour: theme toggle, keyboard shortcuts, simulated live updates.
(function () {
  const root = document.documentElement;

  function storedTheme() {
    try { return localStorage.getItem("factory-theme"); } catch { return null; }
  }

  function applyTheme(theme) {
    if (theme === "light" || theme === "dark") root.setAttribute("data-theme", theme);
    else root.removeAttribute("data-theme");
  }

  function currentTheme() {
    const explicit = root.getAttribute("data-theme");
    if (explicit) return explicit;
    return window.matchMedia("(prefers-color-scheme: dark)").matches ? "dark" : "light";
  }

  function toggleTheme() {
    const next = currentTheme() === "dark" ? "light" : "dark";
    applyTheme(next);
    try { localStorage.setItem("factory-theme", next); } catch { /* storage unavailable */ }
  }

  const saved = storedTheme();
  if (saved) applyTheme(saved);

  document.addEventListener("click", (e) => {
    if (e.target.closest("[data-action='toggle-theme']")) toggleTheme();
  });

  let pendingG = false;
  document.addEventListener("keydown", (e) => {
    if (e.target.matches("input, textarea") || e.metaKey || e.ctrlKey || e.altKey) return;
    const key = e.key.toLowerCase();
    if (key === "t") toggleTheme();
    if (pendingG && key === "d") location.href = "dashboard.html";
    pendingG = key === "g";
  });

  // Live simulation: elapsed timers and token counters on running rows.
  function fmtElapsed(sec) {
    const m = Math.floor(sec / 60), s = sec % 60;
    return m >= 60 ? `${Math.floor(m / 60)}ч ${m % 60}м` : `${m}:${String(s).padStart(2, "0")}`;
  }

  function fmtTokens(n) {
    return n >= 1000 ? `${(n / 1000).toFixed(n >= 100000 ? 0 : 1)}k` : String(n);
  }

  setInterval(() => {
    document.querySelectorAll("[data-elapsed]").forEach((el) => {
      const v = Number(el.dataset.elapsed) + 1;
      el.dataset.elapsed = v;
      el.textContent = fmtElapsed(v);
    });
    document.querySelectorAll("[data-tokens][data-live]").forEach((el) => {
      const v = Number(el.dataset.tokens) + Math.floor(Math.random() * 900);
      el.dataset.tokens = v;
      el.textContent = fmtTokens(v);
    });
  }, 1000);

  document.querySelectorAll("[data-elapsed]").forEach((el) => (el.textContent = fmtElapsed(Number(el.dataset.elapsed))));
  document.querySelectorAll("[data-tokens]").forEach((el) => (el.textContent = fmtTokens(Number(el.dataset.tokens))));
})();
