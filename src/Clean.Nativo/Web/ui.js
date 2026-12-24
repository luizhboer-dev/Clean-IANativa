// Camada visual: janela sem borda, menu lateral, sliders preenchidos, dicas, ripple e efeitos.
// Não muda lógica do app (app.js); só lê/observa o DOM e manda comandos de janela ao host.
{
  const host = window.chrome?.webview;
  const reduce = () => document.documentElement.classList.contains("motion-off");

  // ---------- descanso: para de redesenhar com o jogo na frente ou sem uso ----------
  const REST_AFTER = 8000;
  const root = document.documentElement;
  let restTimer;
  function rest() {
    clearTimeout(restTimer);
    root.classList.add("resting");
  }
  function wake() {
    clearTimeout(restTimer);
    restTimer = setTimeout(rest, REST_AFTER);
    root.classList.remove("resting");
  }
  for (const type of ["pointermove", "pointerdown", "keydown", "wheel"])
    document.addEventListener(type, wake, { passive: true, capture: true });
  window.addEventListener("focus", wake);
  window.addEventListener("blur", rest);
  host?.addEventListener("message", ({ data }) => {
    if (data?.type === "state" && data.capturing) rest();
  });
  wake();

  // ---------- janela: arrastar / minimizar / maximizar / fechar ----------
  const titlebar = document.getElementById("titlebar");
  const interactive = "button,a,input,select,textarea,label,summary,[role=button]";
  titlebar.addEventListener("mousedown", event => {
    if (event.button !== 0 || event.target.closest(interactive)) return;
    host?.postMessage({ type: "window", action: "drag" });
  });
  titlebar.addEventListener("dblclick", event => {
    if (event.target.closest(interactive)) return;
    host?.postMessage({ type: "window", action: "maximize" });
  });
  for (const button of document.querySelectorAll("[data-window]"))
    button.addEventListener("click", () => host?.postMessage({ type: "window", action: button.dataset.window }));
  host?.addEventListener("message", ({ data }) => {
    if (data?.type === "window-state") document.documentElement.classList.toggle("maximized", Boolean(data.maximized));
  });

  // ---------- menu lateral: clique troca de aba + indicador que desliza ----------
  const dock = document.getElementById("clean-nativo-dock");
  const indicator = dock.querySelector(".nav-indicator");
  const cards = [...dock.querySelectorAll(".fps-tab-card")];
  for (const card of cards)
    card.addEventListener("click", () => dock.dispatchEvent(new CustomEvent("tab-change", { detail: { tab: card.dataset.tab } })));
  function moveIndicator() {
    const active = cards.find(card => card.classList.contains("active")) || cards[0];
    indicator.style.transform = `translateY(${active.offsetTop}px)`;
    indicator.style.height = active.offsetHeight + "px";
  }
  new MutationObserver(moveIndicator).observe(dock, { subtree: true, attributes: true, attributeFilter: ["class"] });
  requestAnimationFrame(moveIndicator);
  window.addEventListener("resize", moveIndicator);

  // ---------- título da página: animação ao trocar ----------
  const title = document.getElementById("page-title");
  new MutationObserver(() => {
    title.classList.remove("swap");
    void title.offsetWidth;
    title.classList.add("swap");
  }).observe(title, { childList: true, characterData: true, subtree: true });

  // ---------- status da sessão no rodapé do menu ----------
  const toggle = document.getElementById("activate-toggle");
  const sideStatus = document.getElementById("side-status");
  function syncStatus() {
    const on = toggle.getAttribute("aria-pressed") === "true";
    sideStatus.classList.toggle("on", on);
    toggle.classList.toggle("is-on", on);
  }
  new MutationObserver(syncStatus).observe(toggle, { attributes: true, attributeFilter: ["aria-pressed"] });
  syncStatus();

  // ---------- organização: cards em colunas fixas (sem buracos) + IA em sub-páginas ----------
  const legendOf = fs => (fs.querySelector("legend")?.textContent || "").toLowerCase();
  function arrange(container, spec) {
    const cards = [...container.querySelectorAll(":scope > fieldset")];
    const take = key => {
      const i = cards.findIndex(fs => legendOf(fs).includes(key));
      return i < 0 ? null : cards.splice(i, 1)[0];
    };
    const grid = document.createElement("div");
    grid.className = "cols";
    grid.style.setProperty("--n", spec.length);
    for (const keys of spec) {
      const col = document.createElement("div");
      col.className = "col";
      for (const key of keys) { const fs = take(key); if (fs) col.append(fs); }
      grid.append(col);
    }
    for (const fs of cards) grid.children[grid.children.length - 1].append(fs);
    container.replaceChildren(grid);
    return grid;
  }
  const combat = document.getElementById("macro-combat");
  if (combat) arrange(combat, [["recuo", "rapid"], ["ping"]]);
  const movement = document.getElementById("macro-movement");
  if (movement) arrange(movement, [["slide", "auto jump"], ["paraquedas"]]);

  const aiForm = document.getElementById("ai-form");
  const aiGrid = aiForm?.querySelector(":scope > .macros-grid");
  if (aiGrid) {
    const all = [...aiGrid.querySelectorAll(":scope > fieldset")];
    const pages = [
      { name: "Visão e mira", spec: [["visão"], ["puxão"], ["status", "overlay"]] },
      { name: "Detecção", spec: [["detecção"], ["amostras"]] }
    ];
    const nav = document.createElement("div");
    nav.className = "macro-pages";
    nav.setAttribute("role", "group");
    nav.setAttribute("aria-label", "Páginas da IA");
    const holders = pages.map((page, index) => {
      const holder = document.createElement("div");
      holder.className = "macros-grid";
      const keys = page.spec.flat();
      for (const fs of all) if (keys.some(k => legendOf(fs).includes(k))) holder.append(fs);
      arrange(holder, page.spec);
      holder.hidden = index !== 0;
      const button = document.createElement("button");
      button.type = "button";
      button.className = "secondary";
      button.textContent = page.name;
      button.setAttribute("aria-pressed", String(index === 0));
      button.addEventListener("click", () => {
        holders.forEach((h, i) => { h.hidden = i !== index; });
        nav.querySelectorAll("button").forEach((b, i) => b.setAttribute("aria-pressed", String(i === index)));
        stagger(aiForm.closest("section"));
      });
      nav.append(button);
      return holder;
    });
    aiGrid.replaceWith(nav, ...holders);
  }

  // ---------- textos pequenos viram dica (ícone "i") ----------
  const tooltip = document.getElementById("ui-tooltip");
  function makeTip(text) {
    const tip = document.createElement("span");
    tip.className = "tip";
    tip.tabIndex = 0;
    tip.textContent = "i";
    tip.dataset.tip = text.trim().replace(/\s+/g, " ");
    tip.setAttribute("aria-label", tip.dataset.tip);
    tip.addEventListener("click", event => { event.preventDefault(); event.stopPropagation(); });
    return tip;
  }
  function hintify(source, target, after = false) {
    if (!source || !target || source.id || !source.textContent.trim()) return;
    const tip = makeTip(source.textContent);
    if (after) target.after(tip); else target.append(tip);
    source.remove();
  }
  document.querySelectorAll("section fieldset").forEach(fieldset => {
    const legend = fieldset.querySelector("legend");
    fieldset.querySelectorAll(":scope > p:not([id])").forEach(p => hintify(p, legend));
  });
  document.querySelectorAll(".panel-header > div").forEach(box => {
    const h2 = box.querySelector("h2");
    box.querySelectorAll(":scope > p:not([id])").forEach(p => hintify(p, h2, true));
  });
  document.querySelectorAll(".tuning-row").forEach(row => hintify(row.querySelector(":scope > small"), row.querySelector(":scope > span")));
  document.querySelectorAll(".tuning-toggle small").forEach(small => hintify(small, small.parentElement));
  document.querySelectorAll(".tip-src").forEach(src => hintify(src, src.parentElement));
  const ensembleToggle = document.querySelector('input[name="ensembleEnabled"]')?.closest("label");
  document.querySelectorAll(".ensemble-pick > small").forEach(small => hintify(small, ensembleToggle));
  document.querySelectorAll(".automatic-panel h3 + p:not([id])").forEach(p => hintify(p, p.previousElementSibling));

  let tipFor = null;
  function showTip(tip) {
    tipFor = tip;
    tooltip.textContent = tip.dataset.tip;
    tooltip.hidden = false;
    const r = tip.getBoundingClientRect();
    const w = tooltip.offsetWidth, h = tooltip.offsetHeight;
    let x = r.left + r.width / 2 - w / 2;
    x = Math.max(12, Math.min(innerWidth - w - 12, x));
    let y = r.top - h - 10;
    tooltip.classList.toggle("below", y < 60);
    if (y < 60) y = r.bottom + 10;
    tooltip.style.transform = `translate(${x}px, ${y}px)`;
    requestAnimationFrame(() => tooltip.classList.add("show"));
  }
  function hideTip() {
    tipFor = null;
    tooltip.classList.remove("show");
    setTimeout(() => { if (!tipFor) tooltip.hidden = true; }, 160);
  }
  document.addEventListener("pointerover", e => { const t = e.target.closest?.(".tip"); if (t && t !== tipFor) showTip(t); });
  document.addEventListener("pointerout", e => { if (tipFor && e.target.closest?.(".tip") === tipFor && !tipFor.contains(e.relatedTarget)) hideTip(); });
  document.addEventListener("focusin", e => { if (e.target.classList?.contains("tip")) showTip(e.target); });
  document.addEventListener("focusout", e => { if (e.target === tipFor) hideTip(); });
  document.addEventListener("scroll", () => tipFor && hideTip(), true);

  // ---------- sliders: trilha preenchida (também quando o app.js muda o valor) ----------
  const ranges = [...document.querySelectorAll('input[type="range"]')];
  const last = new WeakMap();
  function paint(range) {
    const min = Number(range.min || 0), max = Number(range.max || 100), v = Number(range.value);
    const p = max > min ? (v - min) / (max - min) * 100 : 0;
    if (last.get(range) === p) return;
    last.set(range, p);
    range.style.setProperty("--p", p.toFixed(2) + "%");
  }
  ranges.forEach(range => {
    paint(range);
    range.addEventListener("input", () => paint(range));
    range.addEventListener("pointerdown", () => range.classList.add("grab"));
  });
  window.addEventListener("pointerup", () => ranges.forEach(r => r.classList.remove("grab")));
  setInterval(() => { if (!root.classList.contains("resting")) ranges.forEach(paint); }, 150);

  // ---------- ripple nos botões ----------
  document.addEventListener("pointerdown", event => {
    const button = event.target.closest?.(".primary,.secondary,.model-actions button,.fps-tab-card");
    if (!button || button.disabled || reduce()) return;
    const r = button.getBoundingClientRect();
    const size = Math.max(r.width, r.height) * 2.2;
    const wave = document.createElement("span");
    wave.className = "ripple";
    wave.style.cssText = `width:${size}px;height:${size}px;left:${event.clientX - r.left - size / 2}px;top:${event.clientY - r.top - size / 2}px`;
    button.append(wave);
    wave.addEventListener("animationend", () => wave.remove());
  });

  // ---------- holofote que segue o cursor nos cards ----------
  document.addEventListener("pointermove", event => {
    const card = event.target.closest?.("fieldset,.panel,.side-status");
    if (!card) return;
    const r = card.getBoundingClientRect();
    card.style.setProperty("--mx", event.clientX - r.left + "px");
    card.style.setProperty("--my", event.clientY - r.top + "px");
  }, { passive: true });

  // ---------- entrada em cascata dos cards ao abrir uma aba ----------
  function stagger(section) {
    if (reduce()) return;
    const items = section.querySelectorAll(":scope fieldset, :scope .tuning-row, :scope .automatic-panel, :scope .input-panel");
    items.forEach((item, i) => {
      item.classList.remove("rise");
      item.style.setProperty("--i", Math.min(i, 14));
      void item.offsetWidth;
      item.classList.add("rise");
    });
  }
  for (const section of document.querySelectorAll("main > section"))
    new MutationObserver(() => { if (section.hasAttribute("data-current")) stagger(section); })
      .observe(section, { attributes: true, attributeFilter: ["data-current"] });
  const first = document.querySelector("main > section[data-current]");
  if (first) stagger(first);

  // ---------- cartões de valor grandes (status da IA) piscam quando mudam ----------
  for (const id of ["ai-fps", "ai-count"]) {
    const node = document.getElementById(id);
    if (!node) continue;
    let prev = node.textContent;
    new MutationObserver(() => {
      if (node.textContent === prev) return;
      prev = node.textContent;
      if (root.classList.contains("resting")) return;
      node.classList.remove("tick");
      void node.offsetWidth;
      node.classList.add("tick");
    }).observe(node, { childList: true, characterData: true, subtree: true });
  }
}
