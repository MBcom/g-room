// Minimal QR encoder: byte mode, error correction M, versions 1-10 (up to 213 bytes, enough for pairing URLs).
function qrMatrix(text){
  const ECC = [0, 10, 16, 26, 18, 24, 16, 18, 22, 22, 26], BLOCKS = [0, 1, 1, 1, 2, 2, 4, 4, 4, 5, 5];
  const bytes = [...new TextEncoder().encode(text)];
  const rawBits = v => { let r = (16 * v + 128) * v + 64; if (v >= 2) { const n = Math.floor(v / 7) + 2; r -= (25 * n - 10) * n - 55; if (v >= 7) r -= 36; } return r; };
  const dataLen = v => (rawBits(v) >> 3) - ECC[v] * BLOCKS[v];
  let ver = 1;
  while (ver <= 10 && 4 + (ver < 10 ? 8 : 16) + bytes.length * 8 > dataLen(ver) * 8) ver++;
  if (ver > 10) throw new Error('Text too long for QR code');

  // Data codewords
  const bits = [], put = (val, n) => { for (let i = n - 1; i >= 0; i--) bits.push(val >> i & 1); };
  put(4, 4); put(bytes.length, ver < 10 ? 8 : 16); bytes.forEach(b => put(b, 8));
  const cap = dataLen(ver) * 8;
  put(0, Math.min(4, cap - bits.length)); while (bits.length % 8) bits.push(0);
  for (let p = 0xEC; bits.length < cap; p ^= 0xEC ^ 0x11) put(p, 8);
  const data = []; for (let i = 0; i < bits.length; i += 8) data.push(parseInt(bits.slice(i, i + 8).join(''), 2));

  // Reed-Solomon over GF(256)/0x11D
  const mul = (x, y) => { let z = 0; for (let i = 7; i >= 0; i--) { z = (z << 1) ^ ((z >> 7) * 0x11D); z ^= (y >> i & 1) * x; } return z; };
  const deg = ECC[ver], gen = Array(deg).fill(0); gen[deg - 1] = 1;
  for (let i = 0, root = 1; i < deg; i++, root = mul(root, 2)) for (let j = 0; j < deg; j++) gen[j] = mul(gen[j], root) ^ (gen[j + 1] ?? 0);
  const rs = d => { const r = Array(deg).fill(0); for (const b of d) { const f = b ^ r.shift(); r.push(0); gen.forEach((g, i) => r[i] ^= mul(g, f)); } return r; };
  const nb = BLOCKS[ver], total = rawBits(ver) >> 3, short = nb - total % nb, shortLen = Math.floor(total / nb) - deg, blocks = [];
  for (let i = 0, k = 0; i < nb; i++) { const d = data.slice(k, k += shortLen + (i < short ? 0 : 1)); blocks.push({ d, e: rs(d) }); }
  const out = [];
  for (let i = 0; i <= shortLen; i++) for (const b of blocks) if (i < b.d.length) out.push(b.d[i]);
  for (let i = 0; i < deg; i++) for (const b of blocks) out.push(b.e[i]);

  // Function patterns
  const n = ver * 4 + 17, m = Array.from({ length: n }, () => Array(n).fill(false)), fn = m.map(r => r.slice());
  const set = (x, y, v) => { if (x >= 0 && y >= 0 && x < n && y < n) { m[y][x] = !!v; fn[y][x] = true; } };
  for (let i = 0; i < n; i++) { set(6, i, i % 2 === 0); set(i, 6, i % 2 === 0); }
  for (const [cx, cy] of [[3, 3], [n - 4, 3], [3, n - 4]])
    for (let dy = -4; dy <= 4; dy++) for (let dx = -4; dx <= 4; dx++) { const d = Math.max(Math.abs(dx), Math.abs(dy)); set(cx + dx, cy + dy, d !== 2 && d !== 4); }
  const al = ver === 1 ? [] : ver < 7 ? [6, 4 * ver + 10] : [6, 2 * ver + 8, 4 * ver + 10], last = al.length - 1;
  al.forEach((x, i) => al.forEach((y, j) => {
    if (i === 0 && j === 0 || i === 0 && j === last || i === last && j === 0) return;
    for (let dy = -2; dy <= 2; dy++) for (let dx = -2; dx <= 2; dx++) set(x + dx, y + dy, Math.max(Math.abs(dx), Math.abs(dy)) !== 1);
  }));
  const format = mask => {
    let r = mask; for (let i = 0; i < 10; i++) r = r << 1 ^ (r >> 9) * 0x537; // error correction M = 00
    const f = (mask << 10 | r) ^ 0x5412, b = i => f >> i & 1;
    for (let i = 0; i <= 5; i++) set(8, i, b(i));
    set(8, 7, b(6)); set(8, 8, b(7)); set(7, 8, b(8));
    for (let i = 9; i < 15; i++) set(14 - i, 8, b(i));
    for (let i = 0; i < 8; i++) set(n - 1 - i, 8, b(i));
    for (let i = 8; i < 15; i++) set(8, n - 15 + i, b(i));
    set(8, n - 8, true);
  };
  format(0);
  if (ver >= 7) {
    let r = ver; for (let i = 0; i < 12; i++) r = r << 1 ^ (r >> 11) * 0x1F25;
    const v = ver << 12 | r;
    for (let i = 0; i < 18; i++) { const a = n - 11 + i % 3, b = Math.floor(i / 3); set(a, b, v >> i & 1); set(b, a, v >> i & 1); }
  }
  // Zigzag placement
  let i = 0;
  for (let right = n - 1; right >= 1; right -= 2) {
    if (right === 6) right = 5;
    for (let vert = 0; vert < n; vert++) for (let j = 0; j < 2; j++) {
      const x = right - j, y = (right + 1 & 2) === 0 ? n - 1 - vert : vert;
      if (!fn[y][x] && i < out.length * 8) { m[y][x] = !!(out[i >> 3] >> 7 - (i & 7) & 1); i++; }
    }
  }
  // Pick the mask with the lowest penalty (runs, 2x2 blocks, dark ratio)
  const MASKS = [(x, y) => (x + y) % 2, (x, y) => y % 2, (x, y) => x % 3, (x, y) => (x + y) % 3, (x, y) => (Math.floor(x / 3) + Math.floor(y / 2)) % 2,
    (x, y) => x * y % 2 + x * y % 3, (x, y) => (x * y % 2 + x * y % 3) % 2, (x, y) => ((x + y) % 2 + x * y % 3) % 2];
  const apply = k => { for (let y = 0; y < n; y++) for (let x = 0; x < n; x++) if (!fn[y][x] && MASKS[k](x, y) === 0) m[y][x] = !m[y][x]; };
  const penalty = () => {
    let p = 0, dark = 0;
    for (const at of [(a, b) => m[a][b], (a, b) => m[b][a]]) for (let a = 0; a < n; a++) for (let b = 1, run = 1; b <= n; b++) {
      if (b < n && at(a, b) === at(a, b - 1)) run++; else { if (run >= 5) p += run - 2; run = 1; }
    }
    for (let y = 0; y < n; y++) for (let x = 0; x < n; x++) { dark += m[y][x]; if (x && y && m[y][x] === m[y][x - 1] && m[y][x] === m[y - 1][x] && m[y][x] === m[y - 1][x - 1]) p += 3; }
    return p + Math.floor(Math.abs(dark / (n * n) - .5) * 20) * 10;
  };
  let best = 0, low = Infinity;
  for (let k = 0; k < 8; k++) { format(k); apply(k); const p = penalty(); if (p < low) { low = p; best = k; } apply(k); }
  format(best); apply(best);
  return m;
}
function qrSvg(text){
  const m = qrMatrix(text), n = m.length;
  const d = m.flatMap((r, y) => r.map((v, x) => v ? `M${x + 4} ${y + 4}h1v1h-1z` : '')).join('');
  return `<svg viewBox="0 0 ${n + 8} ${n + 8}" shape-rendering="crispEdges" role="img" aria-label="QR code with the device address"><path fill="#fff" d="M0 0h${n + 8}v${n + 8}H0z"/><path fill="#141821" d="${d}"/></svg>`;
}
