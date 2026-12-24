// Wird per CDP vor jedem Seitenaufbau injiziert (Page.addScriptToEvaluateOnNewDocument).
// Jede Chrome-Instanz sieht dadurch nur "ihre" Kamera (v4l2loopback card_label) und das Raummikrofon.
// __CAM__ / __MIC__ werden serverseitig ersetzt.
(() => {
  const CAM = __CAM__;
  const MIC = __MIC__;
  const md = navigator.mediaDevices;
  if (!md || md.__meetroom) return;
  Object.defineProperty(md, '__meetroom', { value: true });

  const origEnum = md.enumerateDevices.bind(md);
  const origGum = md.getUserMedia.bind(md);

  const allowed = (d) => {
    if (!d.label) return true; // vor Freigabe: Labels leer
    if (d.kind === 'videoinput') return !CAM || d.label.includes(CAM);
    if (d.kind === 'audioinput') return !MIC || d.label.includes(MIC) || d.deviceId === 'default';
    return true;
  };

  md.enumerateDevices = async () => (await origEnum()).filter(allowed);

  const pick = async (kind, label) => {
    if (!label) return null;
    const d = (await origEnum()).find(x => x.kind === kind && x.label.includes(label));
    return d ? d.deviceId : null;
  };

  const force = async (c, key, kind, label) => {
    if (!c || !c[key]) return;
    const id = await pick(kind, label);
    if (!id) return;
    const base = typeof c[key] === 'object' ? { ...c[key] } : {};
    delete base.deviceId;
    base.deviceId = { exact: id };
    c[key] = base;
  };

  md.getUserMedia = async (constraints) => {
    const c = constraints ? { ...constraints } : constraints;
    await force(c, 'video', 'videoinput', CAM);
    await force(c, 'audio', 'audioinput', MIC);
    return origGum(c);
  };
})();
