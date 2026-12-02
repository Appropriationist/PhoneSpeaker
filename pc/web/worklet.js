// 手机端抖动缓冲：把 10ms 一块的 PCM 存进环形队列，按音频硬件时钟稳定取出。
// 关键：一旦欠载就把缓冲重新攒到目标值再放音，而不是半饥半饱地持续爆音。
class PcmQueue extends AudioWorkletProcessor {
  constructor() {
    super();
    this.cap = Math.floor(sampleRate * 0.5);   // 500ms 容量足够
    this.L = new Float32Array(this.cap);
    this.R = new Float32Array(this.cap);
    this.w = 0; this.r = 0; this.n = 0;
    this.targetMs = 20;          // 默认 20ms（原来 30ms）
    this.playing = false;
    this.peak = 0;
    this.under = 0;
    this.over = 0;
    // 诊断
    this.minN = 1e9;             // 最近窗口内最小缓冲
    this.maxN = 0;
    this.winCount = 0;
    this.lastStutter = 0;

    this.port.onmessage = e => {
      const d = e.data;
      if (d.type === 'target') { this.targetMs = d.ms; return; }
      if (d.type === 'query') { this.report(); return; }
      if (d.type === 'reset') { this.under = 0; this.over = 0; this.minN = 1e9; this.maxN = 0; return; }
      if (d.type !== 'pcm') return;

      const b = d.buf;
      const frames = b.length >> 1;
      if (frames <= 0) return;

      if (this.n + frames > this.cap) {
        const drop = this.n + frames - this.cap;
        this.r = (this.r + drop) % this.cap;
        this.n -= drop;
        this.over++;
      }

      let w = this.w;
      for (let i = 0; i < frames; i++) {
        this.L[w] = b[i * 2];
        this.R[w] = b[i * 2 + 1];
        w = (w + 1) % this.cap;
      }
      this.w = w;
      this.n += frames;
    };
  }

  process(inputs, outputs) {
    const out = outputs[0];
    if (!out || out.length === 0) return true;
    const L = out[0];
    const R = out.length > 1 ? out[1] : out[0];
    const need = L.length;
    const targetFrames = (this.targetMs / 1000) * sampleRate;

    // 记录缓冲区间（诊断用）
    if (this.n < this.minN) this.minN = this.n;
    if (this.n > this.maxN) this.maxN = this.n;

    if (this.n < need) {
      L.fill(0); R.fill(0);
      if (this.playing) {
        this.playing = false;
        this.under++;
        this.lastStutter = currentTime;
      }
      return true;
    }

    if (!this.playing) {
      // 起播门槛：目标值的一半即可起播，减少启动延迟
      if (this.n < targetFrames * 0.6) { L.fill(0); R.fill(0); return true; }
      this.playing = true;
    }

    // 缓冲堆积：跳读追上。阈值放宽到 4 倍目标，避免误判造成跳音
    const maxFrames = targetFrames * 4 + sampleRate * 0.05;
    if (this.n > maxFrames) {
      const drop = Math.floor(this.n - targetFrames);
      this.r = (this.r + drop) % this.cap;
      this.n -= drop;
      this.over++;
    }

    let r = this.r, peak = 0;
    for (let i = 0; i < need; i++) {
      const l = this.L[r], rr = this.R[r];
      L[i] = l; R[i] = rr;
      const a = Math.abs(l) > Math.abs(rr) ? Math.abs(l) : Math.abs(rr);
      if (a > peak) peak = a;
      r = (r + 1) % this.cap;
    }
    this.r = r;
    this.n -= need;
    this.peak = peak > this.peak ? peak : this.peak * 0.6;
    return true;
  }

  report() {
    this.port.postMessage({
      type: 'stats',
      ms: (this.n / sampleRate) * 1000,
      peak: this.peak,
      under: this.under,
      over: this.over,
      minMs: (this.minN / sampleRate) * 1000,
      maxMs: (this.maxN / sampleRate) * 1000,
      playing: this.playing
    });
    // 重置窗口
    this.minN = 1e9;
    this.maxN = 0;
  }
}

registerProcessor('pcm-queue', PcmQueue);
