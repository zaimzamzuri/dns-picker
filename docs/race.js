function glow(canvas, { draw, back = null, most = 380000, still = false, soft = 1, drag = null, passes = 4 }) {
const cv = canvas.getContext('2d', { willReadFrequently: true }), N = 4; let W = 0, H = 0, D = 1, w4 = 0, h4 = 0, F, A, B2, r0, r1, im, px, lut = null, on = false, last = 0, took = 0, count = 0, t0 = performance.now();
const table = () => { lut = back && [0, 1, 2].map((c) => Uint8ClampedArray.from({ length: 2048 }, (_, i) => back[c] + (255 - back[c]) * (1 - Math.exp(-i / 2048 * 5)))); }; table();
const cover = new Float32Array(2048).map((_, i) => 1 - Math.exp(-i / 2048 * 6));
const resize = () => {
const r = canvas.getBoundingClientRect(); if (r.width < 4 || r.height < 4) return false; D = Math.min(devicePixelRatio || 1, Math.sqrt(most / (r.width * r.height)), 2); W = Math.max(8, Math.round(r.width * D) & ~3); H = Math.max(8, Math.round(r.height * D) & ~3); if (canvas.width === W && canvas.height === H && F) return true;
canvas.width = W; canvas.height = H; w4 = W >> 2; h4 = H >> 2; F = new Float32Array(W * H * N); A = new Float32Array(w4 * h4 * N); B2 = new Float32Array(w4 * h4 * N); r0 = new Float32Array(W * N); r1 = new Float32Array(W * N); im = cv.createImageData(W, H); px = im.data; return true;
};
const g = {
get F() { return F; }, get W() { return W; }, get H() { return H; }, get D() { return D; }, w: 0, h: 0, pointer: null, still, spin: 0, yaw: 0, pitch: 0, held: false,
dot(x, y, c, v) { const xi = x | 0, yi = y | 0; if (x < 0 || y < 0 || xi > W - 2 || yi > H - 2) return; const fx = x - xi, fy = y - yi, R = c[0] * v, G = c[1] * v, L = c[2] * v; let q = (yi * W + xi) * N, w = (1 - fx) * (1 - fy); F[q] += R * w; F[q + 1] += G * w; F[q + 2] += L * w; F[q + 3] += v * w; q += N; w = fx * (1 - fy); F[q] += R * w; F[q + 1] += G * w; F[q + 2] += L * w; F[q + 3] += v * w; q += (W - 1) * N; w = (1 - fx) * fy; F[q] += R * w; F[q + 1] += G * w; F[q + 2] += L * w; F[q + 3] += v * w; q += N; w = fx * fy; F[q] += R * w; F[q + 1] += G * w; F[q + 2] += L * w; F[q + 3] += v * w; },
halo(x, y, c, v) { if (x < 0 || y < 0 || x >= w4 * 4 || y >= h4 * 4) return; const q = ((y >> 2) * w4 + (x >> 2)) * N; A[q] += c[0] * v; A[q + 1] += c[1] * v; A[q + 2] += c[2] * v; A[q + 3] += v; },
ball(x, y, rad, c, v = 1, h = 1) { const R = Math.ceil(rad * D * 2), s = 1 / (rad * D * rad * D * .5); if (x < -R || y < -R || x > W + R || y > H + R) return; const x0 = Math.round(x), y0 = Math.round(y), dx = x0 - x, dy = y0 - y; for (let j = -R; j <= R; j++) { const Y = y0 + j; if (Y < 0 || Y >= H) continue; for (let i = -R; i <= R; i++) { const X = x0 + i; if (X < 0 || X >= W) continue; const e = Math.exp(-((i + dx) ** 2 + (j + dy) ** 2) * s) * v; if (e < .008) continue; const q = (Y * W + X) * N; F[q] += c[0] * e; F[q + 1] += c[1] * e; F[q + 2] += c[2] * e; F[q + 3] += e; } } if (h) { const k = v * h * rad * rad * .055 * soft; for (const [i, j] of [[0, 0], [4, 0], [-4, 0], [0, 4], [0, -4], [6, 6], [-6, 6], [6, -6], [-6, -6]]) g.halo(x + i, y + j, c, k); } },
disc(x, y, rad, c, v = 3) { const R = rad * D, a = Math.max(0, Math.ceil(x - R - 1)), b = Math.min(W - 1, x + R + 1), y1 = Math.min(H - 1, y + R + 1); for (let Y = Math.max(0, Math.ceil(y - R - 1)); Y <= y1; Y++) for (let X = a; X <= b; X++) { const d = R - Math.hypot(X - x, Y - y) + .5; if (d <= 0) continue; const e = v * Math.min(1, d), q = (Y * W + X) * N; F[q] += c[0] * e; F[q + 1] += c[1] * e; F[q + 2] += c[2] * e; F[q + 3] += e; } },
line(x0, y0, x1, y1, c, v, wide = 1) { const l = Math.hypot(x1 - x0, y1 - y0); if (!(l < 6000)) return; const m = Math.max(1, l / 1.1 | 0), nx = -(y1 - y0) / (l || 1), ny = (x1 - x0) / (l || 1), k = Math.max(1, Math.round(wide * D)); for (let q = 0; q < k; q++) { const o = (q - (k - 1) / 2) * .8; for (let i = 0; i < m; i++) { const t = i / m; g.dot(x0 + (x1 - x0) * t + nx * o, y0 + (y1 - y0) * t + ny * o, c, v); } } },
tile(x, y, n, c, v) { const x1 = Math.min(W, x + n), y1 = Math.min(H, y + n); x = Math.max(0, x); y = Math.max(0, y); for (let Y = y | 0; Y < y1; Y++) { const a = (Math.min(Y + 1, y1) - Math.max(Y, y)) * v; let q = (Y * W + (x | 0)) * N; for (let X = x | 0; X < x1; X++, q += N) { const e = (Math.min(X + 1, x1) - Math.max(X, x)) * a; F[q] += c[0] * e; F[q + 1] += c[1] * e; F[q + 2] += c[2] * e; F[q + 3] += e; } } },
hide(x, y, rad, keep = 0) { const R = rad * D, a = Math.max(0, Math.ceil(x - R)), b = Math.min(W - 1, x + R), y1 = Math.min(H - 1, y + R); for (let Y = Math.max(0, Math.ceil(y - R)); Y <= y1; Y++) { const s = Math.sqrt(Math.max(0, R * R - (Y - y) ** 2)), from = Math.max(a, Math.ceil(x - s)), to = Math.min(b, x + s); for (let X = from; X <= to; X++) { const q = (Y * W + X) * N; F[q] *= keep; F[q + 1] *= keep; F[q + 2] *= keep; F[q + 3] *= keep; } } },
};
const frame = (now) => {
const r = canvas.getBoundingClientRect(); g.w = r.width; g.h = r.height; F.fill(0); A.fill(0); if (!g.held) { g.spin *= .94; g.yaw += g.spin; }
draw(g, (now - t0) / 1000);
for (let k = 0; k < passes; k++) { const s = k & 1 ? w4 * N : N, a = k & 1 ? B2 : A, to = k & 1 ? A : B2, row = w4 * N, end = a.length;
for (let i = 0; i < end; i++) { const c = k & 1 ? i : i % row, far = k & 1 ? end : row, e = i - s, f = i + s; to[i] = c >= s * 2 && c < far - s * 2 ? (a[e - s] + a[e] + a[i] + a[f] + a[f + s]) * .2 : ((c >= s * 2 ? a[e - s] : 0) + (c >= s ? a[e] : 0) + a[i] + (c < far - s ? a[f] : 0) + (c < far - s * 2 ? a[f + s] : 0)) * .2; } }
const stretch = (y4, R) => { y4 = Math.max(0, Math.min(h4 - 1, y4)); for (let x = 0; x < W; x++) { const u = Math.max(0, (x - 1.5) / 4), i = Math.min(w4 - 2, u | 0), t = u - i, q = (y4 * w4 + i) * N, o = x * N; R[o] = A[q] + (A[q + 4] - A[q]) * t; R[o + 1] = A[q + 1] + (A[q + 5] - A[q + 1]) * t; R[o + 2] = A[q + 2] + (A[q + 6] - A[q + 2]) * t; R[o + 3] = A[q + 3] + (A[q + 7] - A[q + 3]) * t; } };
let up = -9; for (let y = 0; y < H; y++) { const u = (y - 1.5) / 4, i = Math.floor(u), t = u - i; if (i !== up) { if (i === up + 1) { const x = r0; r0 = r1; r1 = x; } else stretch(i, r0); stretch(i + 1, r1); up = i; }
let q = y * W * 4, o = q; const end = W * 4;
if (lut) for (let x = 0; x < end; x += 4, q += 4, o += 4) { const a = (F[o] + r0[x] + (r1[x] - r0[x]) * t) * 512 | 0, b = (F[o + 1] + r0[x + 1] + (r1[x + 1] - r0[x + 1]) * t) * 512 | 0, c = (F[o + 2] + r0[x + 2] + (r1[x + 2] - r0[x + 2]) * t) * 512 | 0; px[q] = lut[0][a > 2047 ? 2047 : a]; px[q + 1] = lut[1][b > 2047 ? 2047 : b]; px[q + 2] = lut[2][c > 2047 ? 2047 : c]; px[q + 3] = 255; }
else for (let x = 0; x < end; x += 4, q += 4, o += 4) { const s = F[o + 3] + r0[x + 3] + (r1[x + 3] - r0[x + 3]) * t; if (s < .004) { px[q + 3] = 0; continue; } const k = 255 / s, m = s * 341 | 0; px[q] = (F[o] + r0[x] + (r1[x] - r0[x]) * t) * k; px[q + 1] = (F[o + 1] + r0[x + 1] + (r1[x + 1] - r0[x + 1]) * t) * k; px[q + 2] = (F[o + 2] + r0[x + 2] + (r1[x + 2] - r0[x + 2]) * t) * k; px[q + 3] = cover[m > 2047 ? 2047 : m] * 255; } }
cv.putImageData(im, 0, 0);
};
const loop = (now) => { if (!on) return; if (now - last > 30 && F) { const t = performance.now(); last = now; frame(t); took = took * .95 + (performance.now() - t) * .05; if (!(++count % 30)) canvas.dataset.ms = took.toFixed(1); if (took > 24 && most > 120000) { most *= .7; took = 12; F = null; resize(); } } requestAnimationFrame(loop); };
const once = () => { if (resize() && (still || !on)) frame(still ? t0 + 1e6 : performance.now()); };
new ResizeObserver(once).observe(canvas); once();
new IntersectionObserver(([e]) => { g.seen = e.isIntersecting; if (g.seen && !on && !still) { on = true; requestAnimationFrame(loop); } else if (!g.seen) on = false; }).observe(canvas);
let grip = null; canvas.addEventListener('pointermove', (e) => { const r = canvas.getBoundingClientRect(); g.pointer = [(e.clientX - r.left) / r.width * W, (e.clientY - r.top) / r.height * H]; if (!grip) return; const a = g.yaw; g.yaw = grip[2] + (e.clientX - grip[0]) / r.width * 3.4; g.spin = (g.yaw - a) * .7; if (e.pointerType === 'mouse') g.pitch = Math.max(-1, Math.min(1, grip[3] + (e.clientY - grip[1]) / r.height * 2)); if (still) once(); });
canvas.addEventListener('pointerleave', () => { g.pointer = null; });
if (drag) { canvas.style.touchAction = 'pan-y'; canvas.style.cursor = 'grab'; canvas.addEventListener('pointerdown', (e) => { grip = [e.clientX, e.clientY, g.yaw, g.pitch]; g.held = true; canvas.setPointerCapture(e.pointerId); canvas.style.cursor = 'grabbing'; drag(); }); for (const k of ['pointerup', 'pointercancel', 'lostpointercapture']) canvas.addEventListener(k, () => { grip = null; g.held = false; canvas.style.cursor = 'grab'; }); }
g.once = once; g.paper = (c) => { back = c; table(); once(); }; return g;
}
export function race(canvas, { services, tags, answered = () => {}, round = () => {}, back = [6, 16, 31] }) {
const still = matchMedia('(prefers-reduced-motion: reduce)').matches, far = Math.max(...services.map((s) => s.ms)), at = (ms) => Math.sqrt(ms / far), LONG = 5.2, REST = 1.7, BLUE = [.22, .56, 1], ICE = [.55, .85, 1], GOLD = [1, .72, .14], GREEN = [.2, 1, .5], RED = [1, .25, .2];
const seat = services.map((s, i) => { const a = -1.15 + i * 2.39996 + (s.turn ?? 0), r = at(s.ms); return [Math.cos(a) * r, Math.sin(a) * r]; }), grid = [25, 50, 100, 200, 300].filter((m) => m < far); let n = 0, was = -1, done = new Set();
const draw = (g, t) => {
if (still) t = LONG * .34; const T = t % (LONG + REST), lap = Math.floor(t / (LONG + REST)); if (lap !== was) { was = lap; n++; done = new Set(); round(); }
const slim = g.W / g.D < 600, S = slim ? g.W * .46 : Math.min(g.W * .43, g.H * .86), cx = g.W / 2, cy = g.H * (slim ? .56 : .55), yaw = g.yaw + (still ? .3 : t * .045), tilt = Math.max(.22, Math.min(1.3, (slim ? .82 : .46) + g.pitch * .6)), sy = Math.sin(yaw), cw = Math.cos(yaw), sp = Math.sin(tilt), cp = Math.cos(tilt), cam = 3.1;
const see = (x, y, z) => { const a = x * cw + z * sy, b = z * cw - x * sy, u = y * cp - b * sp, d = y * sp + b * cp, k = cam / (cam - d); return [cx + a * S * k, cy - u * S * k, k, d]; };
const ring = (r, X, Z, c, v, wide = 1, m = 120) => { let o = null; for (let i = 0; i <= m; i++) { const p = see(X + Math.cos(i / m * 6.2832) * r, 0, Z + Math.sin(i / m * 6.2832) * r); if (o) g.line(o[0], o[1], p[0], p[1], c, v * p[2] * p[2], wide); o = p; } };
for (let y = 0; y < g.H; y += 4) for (let x = 0; x < g.W; x += 4) { const e = Math.hypot((x - cx) / (S * 1.1), (y - cy) / (S * .6)); if (e < 1.4) g.halo(x, y, BLUE, .16 * Math.exp(-e * e * 3)); }
for (const m of grid) ring(at(m), 0, 0, BLUE, .2);
for (let i = 0; i < 24; i++) { const a = i / 24 * 6.2832, p = see(Math.cos(a) * .06, 0, Math.sin(a) * .06), q = see(Math.cos(a) * 1.08, 0, Math.sin(a) * 1.08); g.line(p[0], p[1], q[0], q[1], BLUE, .055); }
const w = T / LONG; if (w < .22) ring(Math.min(1.1, .08 + w * 5.2), 0, 0, ICE, .8 * (1 - w / .22), 1.6, 150);
const order = services.map((s, i) => [see(seat[i][0], 0, seat[i][1])[3], s, i]).sort((a, b) => a[0] - b[0]);
for (const [, s, i] of order) {
const lost = s.lost && (n % s.lost === 0), take = s.ms / far * LONG, u = T / take, home = u >= 1 && !lost, c = lost && u > .5 ? RED : s.now ? GOLD : i < 2 ? GREEN : ICE, high = .13 + .3 * (1 - Math.min(1, at(s.ms))) ** 1.4 + (home ? .035 * Math.exp(-(T - take) * 3) : 0), [x, z] = seat[i], top = see(x, high, z);
if (home && !done.has(i)) { done.add(i); answered(i, T); }
ring(.034, x, z, c, .7, 1, 22);
for (let k = 0; k < 26; k++) { const p = see(x, high * k / 26, z); g.ball(p[0], p[1], 1.7 * p[2], c, (home ? 1 : .42) * (.3 + k / 26 * .75), .5); } g.ball(top[0], top[1], (home ? 5.2 : 3.4) * top[2], c, home ? 2.2 : 1, home ? 1.5 : 1);
const arc = (v) => { const e = v < .5 ? v * 2 : 2 - v * 2; return see(x * e, .035 + high * e + Math.sin(Math.PI * e) * .16 * (v < .5 ? 1 : .55), z * e); };
if (u < 1 && !(lost && u > .5)) for (let k = 0; k < 16; k++) { const v = u - k * .012; if (v < 0) break; const p = arc(v); g.ball(p[0], p[1], (3.1 - k * .15) * p[2], k ? c : [1, 1, 1], (1 - k / 16) * 1.6, .8); }
const e = tags[i]; if (e) { const half = (e.wide ??= e.offsetWidth) / 2 + 2; e.style.transform = `translate(${Math.max(half, Math.min(g.w - half, top[0] / g.D)).toFixed(1)}px,${(top[1] / g.D - 11).toFixed(1)}px) translate(-50%,-100%)`; e.classList.toggle('home', home); e.classList.toggle('lost', !!lost && u > .5); e.style.zIndex = Math.round(top[2] * 100); }
}
const p0 = see(0, .02, 0), beat = Math.max(0, ...services.map((s, i) => done.has(i) ? Math.exp(-(T - s.ms / far * LONG) * 7) : 0)); g.ball(p0[0], p0[1], 8 + beat * 5, BLUE, 1.7, 1.3); g.ball(p0[0], p0[1], 3.6, [1, 1, 1], 2); ring(.05, 0, 0, ICE, .8, 1, 40); ring(.07, 0, 0, ICE, .8, 1, 40);
if (tags.me) tags.me.style.transform = `translate(${(p0[0] / g.D).toFixed(1)}px,${(p0[1] / g.D + 14).toFixed(1)}px) translate(-50%,0)`; (tags.rings ?? []).forEach(([ms, el]) => { const p = see(Math.cos(1.9 + yaw) * at(ms), 0, Math.sin(1.9 + yaw) * at(ms)); el.style.transform = `translate(${(p[0] / g.D).toFixed(1)}px,${(p[1] / g.D).toFixed(1)}px) translate(-50%,-50%)`; });
};
return glow(canvas, { draw, back, still, most: 460000, drag: () => canvas.dispatchEvent(new Event('grab')) });
}

