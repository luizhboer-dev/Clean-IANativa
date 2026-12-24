const host = window.chrome?.webview;
const notice = document.getElementById("notice");
const inputMode = document.getElementById("input-mode");
const optimizedButton = document.getElementById("optimized-toggle");
const activateToggle = document.getElementById("activate-toggle");
const automaticEnabled = document.getElementById("automatic-enabled");
const automaticProcess = document.getElementById("automatic-process");
const automaticRefresh = document.getElementById("automatic-refresh");
const macrosForm = document.getElementById("macros-form");
const macroFields = [...macrosForm.querySelectorAll("[name]")];
const macrosStatus = document.getElementById("macros-status");
let savedMacros = null;
let macroSaveTimer = null;
const inputHints = {
  auto: "Recomendado. Usa o Interception para capturar teclado e mouse. Sem o driver, usa a captura do Windows.",
  windows: "Sem driver. Bloqueia o teclado e o ponteiro, mas jogos que usam Raw Input ainda recebem o mouse e podem alternar o HUD."
};
let automaticSettings = { enabled: false, processName: "" };
let automaticApplications = [];
let sessionActive = false;
let noticeTimer;

for (const select of macrosForm.querySelectorAll("[data-macro-key]")) {
  for (const key of "ABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789") {
    const value = /[0-9]/.test(key) ? "Digit" + key : "Key" + key;
    select.add(new Option(key, value));
  }
  for (const [value, label] of [["AltLeft", "Alt esquerdo"], ["AltRight", "Alt direito"],
    ["Numpad0", "0 numérico"], ["Space", "Espaço"], ["KeyC", "C"]])
    select.add(new Option(label, value));
  select.value = select.dataset.macroKey;
}

function showNotice(message) {
  clearTimeout(noticeTimer);
  notice.textContent = message;
  notice.hidden = false;
  noticeTimer = setTimeout(() => notice.hidden = true, 4400);
}

function readMacros() {
  return Object.fromEntries(macroFields.map(field => [
    field.name,
    field.type === "checkbox" ? field.checked : field.type === "range" ? field.valueAsNumber : field.value
  ]));
}

function updateMacroOutputs() {
  for (const slider of macroFields.filter(field => field.type === "range")) {
    const output = macrosForm.querySelector(`output[for="${slider.id}"]`);
    if (output) output.value = slider.value + (slider.name.endsWith("Ms") ? " ms" : "");
  }
}

function autoSaveMacros() {
  if (!host || !savedMacros || !macrosForm.checkValidity()) return;
  const current = readMacros();
  if (sameValues(current, savedMacros)) return;
  savedMacros = current;
  host.postMessage({ type: "macros", nativeMacroSettings: current });
  if (macrosStatus) macrosStatus.textContent = "Macros salvas automaticamente.";
}

function loadMacros(settings) {
  savedMacros = settings;
  for (const field of macroFields) {
    if (field.name in settings) {
      if (field.type === "checkbox") field.checked = settings[field.name];
      else field.value = settings[field.name];
    }
  }
  updateMacroOutputs();
}

macrosForm.addEventListener("input", () => {
  updateMacroOutputs();
  clearTimeout(macroSaveTimer);
  macroSaveTimer = setTimeout(autoSaveMacros, 250);
});
macrosForm.addEventListener("submit", event => event.preventDefault());

for (const group of macrosForm.querySelectorAll("[data-macro-group]")) {
  group.addEventListener("click", () => {
    for (const option of macrosForm.querySelectorAll("[data-macro-group]")) {
      const selected = option === group;
      option.setAttribute("aria-pressed", String(selected));
      document.getElementById("macro-" + option.dataset.macroGroup).hidden = !selected;
    }
  });
}

const aiForm = document.getElementById("ai-form");
const aiStatus = document.getElementById("ai-status");
const aiFps = document.getElementById("ai-fps");
const aiCount = document.getElementById("ai-count");
let savedAiVision = null;
let aiSaveTimer = null;

function readAi() {
  const e = aiForm.elements;
  return {
    enabled: e.enabled.checked,
    modelPath: e.modelPath.value.trim(),
    executionProvider: e.executionProvider.value,
    captureSize: e.captureSize.valueAsNumber,
    confidence: e.confidence.valueAsNumber / 100,
    nmsIou: e.nmsIou.valueAsNumber / 100,
    maxFps: e.maxFps.valueAsNumber,
    gpuBudget: e.gpuBudget.valueAsNumber,
    showOverlay: e.showOverlay.checked,
    showBoxes: e.showBoxes.checked,
    showFovRing: e.showFovRing.checked,
    fovRadius: e.fovRadius.valueAsNumber,
    fovColor: e.fovColor.value.toUpperCase(),
    autoFov: e.autoFov.checked,
    autoFovScale: e.autoFovScale.valueAsNumber,
    aimEnabled: e.aimEnabled.checked,
    aimActivation: e.aimActivation.value,
    aimForce: e.aimForce.valueAsNumber,
    aimDynamic: e.aimDynamic.checked,
    aimForceMax: e.aimForceMax.valueAsNumber,
    aimSmooth: e.aimSmooth.valueAsNumber,
    aimHeadBias: e.aimHeadBias.valueAsNumber,
    ensembleEnabled: e.ensembleEnabled.checked,
    ensembleModels: [...e.ensembleModels.selectedOptions].map(o => o.value),
    multiScale: e.multiScale.checked,
    falsePositiveFilter: e.falsePositiveFilter.checked,
    confirmScore: e.confirmScore.valueAsNumber / 100,
    recordSamples: e.recordSamples.checked,
    recordOnlyAiming: e.recordOnlyAiming.checked,
    gpuPriority: e.gpuPriority.value
  };
}

let ensembleSelection = [];
function applyEnsembleSelection() {
  const sel = aiForm.elements.ensembleModels;
  if (!sel) return;
  [...sel.options].forEach(o => { o.selected = ensembleSelection.includes(o.value); });
}

function updateAiOutputs() {
  const set = (id, text) => { const o = aiForm.querySelector(`output[for="${id}"]`); if (o) o.value = text; };
  set("aiConfidence", aiForm.elements.confidence.value + "%");
  set("aiNmsIou", aiForm.elements.nmsIou.value + "%");
  set("aiCaptureSize", aiForm.elements.captureSize.value + " px");
  set("aiMaxFps", aiForm.elements.maxFps.value);
  set("aiGpuBudget", aiForm.elements.gpuBudget.value + "%");
  set("aiFovRadius", aiForm.elements.fovRadius.value + " px");
  set("aiFovColor", aiForm.elements.fovColor.value.toUpperCase());
  set("aiAutoFovScale", aiForm.elements.autoFovScale.value + "%");
  set("aiForce", aiForm.elements.aimForce.value + "%");
  set("aiForceMax", aiForm.elements.aimForceMax.value + "%");
  set("aiSmooth", aiForm.elements.aimSmooth.value + "%");
  set("aiHeadBias", aiForm.elements.aimHeadBias.value + "%");
  set("aiConfirmScore", aiForm.elements.confirmScore.value + "%");
}

function loadAi(settings) {
  const e = aiForm.elements;
  e.enabled.checked = Boolean(settings.enabled);
  e.modelPath.value = settings.modelPath || "";
  e.executionProvider.value = settings.executionProvider || "dml";
  e.captureSize.value = settings.captureSize;
  e.confidence.value = Math.round((settings.confidence ?? 0.25) * 100);
  e.nmsIou.value = Math.round((settings.nmsIou ?? 0.45) * 100);
  e.maxFps.value = settings.maxFps;
  e.gpuBudget.value = settings.gpuBudget ?? 25;
  e.showOverlay.checked = Boolean(settings.showOverlay);
  e.showBoxes.checked = Boolean(settings.showBoxes);
  e.showFovRing.checked = Boolean(settings.showFovRing);
  e.fovRadius.value = settings.fovRadius;
  e.fovColor.value = (settings.fovColor || "#5AC8FF").toLowerCase();
  e.autoFov.checked = Boolean(settings.autoFov);
  e.autoFovScale.value = settings.autoFovScale ?? 100;
  e.aimEnabled.checked = Boolean(settings.aimEnabled);
  e.aimActivation.value = settings.aimActivation || "ads";
  e.aimForce.value = settings.aimForce ?? 75;
  e.aimDynamic.checked = Boolean(settings.aimDynamic);
  e.aimForceMax.value = settings.aimForceMax ?? 150;
  e.aimSmooth.value = settings.aimSmooth ?? 45;
  e.aimHeadBias.value = settings.aimHeadBias ?? 25;
  e.ensembleEnabled.checked = Boolean(settings.ensembleEnabled);
  ensembleSelection = settings.ensembleModels || [];
  applyEnsembleSelection();
  e.multiScale.checked = settings.multiScale ?? true;
  e.falsePositiveFilter.checked = settings.falsePositiveFilter ?? true;
  e.confirmScore.value = Math.round((settings.confirmScore ?? 0.45) * 100);
  e.recordSamples.checked = Boolean(settings.recordSamples);
  e.recordOnlyAiming.checked = settings.recordOnlyAiming ?? true;
  e.gpuPriority.value = settings.gpuPriority || "realtime";
  updateAiOutputs();
  savedAiVision = readAi();
}

function loadModels(data) {
  const models = data.models || [];
  const current = data.current || "";
  const option = (value, text) => { const o = document.createElement("option"); o.value = value; o.textContent = text; return o; };
  const select = aiForm.elements.modelPath;
  select.innerHTML = "";
  models.forEach(m => select.appendChild(option(m.path, m.name)));
  if (current && ![...select.options].some(o => o.value === current))
    select.appendChild(option(current, current.split(/[\\/]/).pop()));
  if (current) select.value = current;
  const ens = aiForm.elements.ensembleModels;
  if (ens) {
    const paths = new Set(models.map(m => m.path));
    const all = models.slice();
    ensembleSelection.forEach(p => { if (!paths.has(p)) { all.push({ path: p, name: p.split(/[\\/]/).pop() }); paths.add(p); } });
    ens.innerHTML = "";
    all.forEach(m => ens.appendChild(option(m.path, m.name)));
    applyEnsembleSelection();
  }
  const count = models.length;
  const label = document.getElementById("aiModelCount");
  if (label) label.textContent = count + (count === 1 ? " modelo disponível" : " modelos disponíveis");
  savedAiVision = readAi();
}

function autoSaveAi() {
  if (!host || !savedAiVision) return;
  const current = readAi();
  if (sameValues(current, savedAiVision)) return;
  savedAiVision = current;
  host.postMessage({ type: "ai-vision", aiVision: current });
}

aiForm.addEventListener("input", () => {
  updateAiOutputs();
  clearTimeout(aiSaveTimer);
  aiSaveTimer = setTimeout(autoSaveAi, 300);
});
aiForm.addEventListener("submit", event => event.preventDefault());
document.getElementById("aiImportModel")?.addEventListener("click", () => { if (host) host.postMessage({ type: "import-model" }); });
document.getElementById("aiReloadModels")?.addEventListener("click", () => { if (host) host.postMessage({ type: "list-models" }); });
document.getElementById("aiOpenSamples")?.addEventListener("click", () => { if (host) host.postMessage({ type: "open-samples" }); });

const sameValues = (left, right) => Object.keys(left).every(key => left[key] === right?.[key]);

function applyState(message) {
  renderOptimized(message.optimized);
  renderInputMode(message.inputMode);
  if (message.automaticSettings && !sameValues(automaticSettings, message.automaticSettings)) {
    automaticSettings = message.automaticSettings;
    renderAutomaticSettings();
  }
  if (!savedMacros && message.macroSettings) loadMacros(message.macroSettings);
  if (!savedAiVision && message.aiVision) loadAi(message.aiVision);
  sessionActive = message.active;
  activateToggle.textContent = sessionActive ? "Desativar" : "Ativar";
  activateToggle.setAttribute("aria-pressed", String(sessionActive));
  document.getElementById("source-status").textContent = message.exclusive
    ? (message.windowsInput ? "Captura ativa · Windows (mouse visível ao jogo)" : "Captura ativa · Interception")
    : message.inputMode === "windows" ? "Exclusivo do Windows selecionado"
      : "Modo exclusivo selecionado";
  document.getElementById("session-status").textContent = !sessionActive
    ? "Mouse e teclado nativos. Zero input lag."
    : message.automaticSuspended ? "Automático pausado. Pressione apóstrofo (') para retomar."
      : automaticSettings.enabled && !automaticSettings.processName ? "Selecione o jogo monitorado em Entrada."
      : automaticSettings.enabled && message.capturing ? "Sessão ativa. Captura automática."
      : automaticSettings.enabled ? "Automático aguardando o jogo em foco com o cursor oculto."
      : message.capturing ? "Capturando na janela selecionada. Apóstrofo (') desarma."
      : message.armed ? "Pausado. Volte à janela ou use apóstrofo (')."
        : "Ativo. No jogo, pressione apóstrofo (') para começar.";
  const status = document.getElementById("side-status-title");
  const sub = document.getElementById("side-status-sub");
  status.textContent = message.capturing ? "Capturando" : sessionActive ? "Ativo" : "Inativo";
  sub.textContent = message.capturing ? "Jogo em foco" : "Mouse e teclado nativos";
}

function renderOptimized(on) {
  optimizedButton.disabled = !host;
  optimizedButton.setAttribute("aria-pressed", String(Boolean(on)));
  document.getElementById("optimized-state").textContent = on ? "Ligado" : "Desligado";
  for (const note of document.querySelectorAll("[data-optimized-note]")) note.hidden = !on;
}

function renderInputMode(mode) {
  inputMode.value = mode;
  document.getElementById("input-hint").textContent = inputHints[mode] || inputHints.auto;
}

function renderAutomaticSettings() {
  automaticEnabled.checked = automaticSettings.enabled;
  automaticProcess.replaceChildren(new Option("Selecione uma janela aberta", ""));
  for (const { processName, title } of automaticApplications) {
    const option = new Option(title.length > 64 ? title.slice(0, 61) + "…" : title, processName);
    automaticProcess.add(option);
  }
  if (automaticSettings.processName && !automaticApplications.some(app => app.processName === automaticSettings.processName))
    automaticProcess.add(new Option(automaticSettings.processName + " · aguardando abrir", automaticSettings.processName));
  automaticProcess.value = automaticSettings.processName;
}

function saveAutomaticSettings() {
  host?.postMessage({ type: "automatic-settings",
    automaticSettings: { enabled: automaticEnabled.checked, processName: automaticProcess.value } });
}

automaticEnabled.addEventListener("change", saveAutomaticSettings);
automaticProcess.addEventListener("change", saveAutomaticSettings);
automaticRefresh.addEventListener("click", () => host?.postMessage({ type: "automatic-applications" }));

optimizedButton.addEventListener("click", () => host?.postMessage({ type: "optimized", down: optimizedButton.getAttribute("aria-pressed") !== "true" }));
activateToggle.addEventListener("click", () => host?.postMessage({ type: "activate", down: !sessionActive }));
inputMode.addEventListener("change", () => host?.postMessage({ type: "input-mode", inputMode: inputMode.value }));

const dock = document.getElementById("clean-nativo-dock");
const tabs = {
  macros: { hash: "#macros", panel: document.getElementById("macros"), title: "Macros" },
  entrada: { hash: "#entrada", panel: document.getElementById("entrada"), title: "Entrada" },
  ia: { hash: "#ia", panel: document.getElementById("ia"), title: "IA Assist" },
  assistente: { hash: "#assistente", panel: document.getElementById("assistente"), title: "Clean Helper" }
};
const interfaceMotion = document.getElementById("interface-motion");
interfaceMotion.checked = localStorage.getItem("clean.interfaceMotion") !== "off";
function applyInterfaceMotion() {
  document.documentElement.classList.toggle("motion-off", !interfaceMotion.checked);
}
interfaceMotion.addEventListener("change", () => {
  localStorage.setItem("clean.interfaceMotion", interfaceMotion.checked ? "on" : "off");
  applyInterfaceMotion();
});
applyInterfaceMotion();
let currentTab = null;
let pageAnimations = [];

function updateNavigation() {
  const next = Object.values(tabs).find(tab => tab.hash === location.hash) || tabs.macros;
  if (next === currentTab) return;

  const previous = currentTab;
  const animate = previous && interfaceMotion.checked;
  currentTab = next;
  pageAnimations.forEach(animation => animation.cancel());
  pageAnimations = [];

  for (const tab of Object.values(tabs)) {
    tab.panel.inert = tab !== next;
    tab.panel.hidden = tab !== next && !(animate && tab === previous);
    tab.panel.toggleAttribute("data-current", tab === next);
  }
  document.getElementById("page-title").textContent = next.title;
  for (const card of dock.querySelectorAll("[data-tab]")) {
    const selected = tabs[card.dataset.tab] === next;
    card.classList.toggle("active", selected);
    card.setAttribute("aria-pressed", String(selected));
    if (selected) card.setAttribute("aria-current", "page");
    else card.removeAttribute("aria-current");
  }
  if (next === tabs.entrada) host?.postMessage({ type: "automatic-applications" });

  if (animate) {
    const order = Object.values(tabs);
    const direction = order.indexOf(next) > order.indexOf(previous) ? 1 : -1;
    const offset = 70;
    const leave = previous.panel.animate({
      transform: ["translate3d(0,0,0) scale(1)", `translate3d(${-direction * offset}px,0,0) scale(.97)`],
      opacity: [1, 0], filter: ["blur(0)", "blur(10px)"]
    }, { duration: 320, easing: "cubic-bezier(.4,0,.2,1)", fill: "both" });
    const enter = next.panel.animate({
      transform: [`translate3d(${direction * offset}px,0,0) scale(.985)`, "translate3d(0,0,0) scale(1)"],
      opacity: [0, 1], filter: ["blur(12px) saturate(1.4)", "blur(0) saturate(1)"]
    }, { duration: 560, delay: 90, easing: "cubic-bezier(.16,1,.3,1)", fill: "both" });
    pageAnimations = [leave, enter];
    leave.onfinish = () => {
      if (currentTab !== previous) previous.panel.hidden = true;
      leave.cancel();
    };
    enter.onfinish = () => enter.cancel();
  }
}

dock.addEventListener("tab-change", event => {
  const next = tabs[event.detail.tab];
  if (!next || next === currentTab) return;
  history.pushState(null, "", next.hash);
  updateNavigation();
});
window.addEventListener("hashchange", updateNavigation);
updateNavigation();

if (host) {
  inputMode.disabled = false;
  automaticEnabled.disabled = false;
  automaticProcess.disabled = false;
  automaticRefresh.disabled = false;
  activateToggle.disabled = false;
  host.addEventListener("message", ({ data }) => {
    if (data.type === "state") applyState(data);
    if (data.type === "macros") loadMacros(data.macroSettings);
    if (data.type === "ai-vision") loadAi(data.aiVision);
    if (data.type === "ai-models") loadModels(data);
    if (data.type === "ai-vision-runtime") {
      aiFps.textContent = data.fps;
      aiCount.textContent = data.count;
      if (aiStatus && data.running) aiStatus.textContent = `IA ativa · ${data.fps} FPS · ${data.count} alvo(s).`;
    }
    if (data.type === "automatic-applications") {
      automaticApplications = data.applications;
      renderAutomaticSettings();
    }
    if (data.type === "notice") showNotice(data.message);
    if (data.type === "window-state") {
      document.documentElement.classList.toggle("maximized", data.maximized);
    }
    if (data.type === "open-diagnostics") {
      history.pushState(null, "", "#assistente");
      updateNavigation();
    }
  });
  host.postMessage({ type: "ready" });
}
