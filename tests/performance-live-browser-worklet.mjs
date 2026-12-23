const maxRingFrames = 8192;
const maxFixtureFrames = 28800;

class BufferedFixturePlayback extends AudioWorkletProcessor {
  constructor() {
    super();
    this.ring = new Float32Array(maxRingFrames);
    this.outputPcm = new Int16Array(maxFixtureFrames);
    this.generation = 0;
    this.reset();
    this.port.onmessage = ({data}) => this.command(data);
  }

  reset() {
    this.ring.fill(0);
    this.outputPcm.fill(0);
    this.running = false;
    this.handed = 0;
    this.consumed = 0;
    this.outputFrames = 0;
    this.renderQuanta = 0;
    this.underrunFrames = 0;
    this.nonzeroSamples = 0;
    this.sampleEnergy = 0;
    this.contextEndFrame = 0;
    this.lastQuantumPeak = 0;
  }

  snapshot() {
    return {
      generation: this.generation, handed: this.handed, consumed: this.consumed,
      queued: this.handed - this.consumed, outputFrames: this.outputFrames,
      renderQuanta: this.renderQuanta, underrunFrames: this.underrunFrames,
      nonzeroSamples: this.nonzeroSamples, sampleEnergy: this.sampleEnergy,
      contextEndFrame: this.contextEndFrame, lastQuantumPeak: this.lastQuantumPeak, running: this.running
    };
  }

  command(message) {
    const {id, type, generation} = message;
    let outcome = 'accepted';
    if (!Number.isSafeInteger(generation) || generation < 1) {
      outcome = 'invalid';
    } else if (type === 'reset' && generation > this.generation) {
      this.generation = generation;
      this.reset();
    } else if (generation !== this.generation) {
      outcome = 'stale';
    } else if (type === 'append') {
      const {start, samples} = message;
      if (!(samples instanceof Float32Array) || samples.length < 1 || samples.length > 4096 ||
          start !== this.handed || this.handed + samples.length > maxFixtureFrames ||
          this.handed - this.consumed + samples.length > maxRingFrames ||
          !samples.every(value => Number.isFinite(value) && Math.abs(value) <= 1)) {
        outcome = 'invalid';
      } else {
        const offset = this.handed % maxRingFrames;
        const first = Math.min(samples.length, maxRingFrames - offset);
        this.ring.set(samples.subarray(0, first), offset);
        this.ring.set(samples.subarray(first), 0);
        this.handed += samples.length;
      }
    } else if (type === 'start') {
      this.running = true;
    } else if (type === 'hold') {
      this.running = false;
    } else if (type === 'capture' && !this.running) {
      const pcm = this.outputPcm.slice(0, this.consumed);
      this.port.postMessage({type: 'ack', id, outcome, ...this.snapshot(), pcm}, [pcm.buffer]);
      return;
    } else {
      outcome = 'invalid';
    }
    this.port.postMessage({type: 'ack', id, outcome, ...this.snapshot()});
  }

  process(_inputs, outputs) {
    const output = outputs[0]?.[0];
    if (!output?.length || !this.generation) return true;
    output.fill(0);
    const copied = this.running ? Math.min(output.length, this.handed - this.consumed) : 0;
    this.lastQuantumPeak = 0;
    for (let index = 0; index < copied; index++) {
      const offset = (this.consumed + index) % maxRingFrames;
      const value = this.ring[offset];
      this.ring[offset] = 0;
      output[index] = value;
      this.outputPcm[this.consumed + index] = Math.max(-32768, Math.min(32767, Math.round(output[index] * 32768)));
      this.nonzeroSamples += Number(output[index] !== 0);
      this.sampleEnergy += output[index] * output[index];
    }
    for (const value of output) this.lastQuantumPeak = Math.max(this.lastQuantumPeak, Math.abs(value));
    this.consumed += copied;
    this.outputFrames += output.length;
    this.renderQuanta++;
    this.contextEndFrame = currentFrame + output.length;
    if (this.running) {
      this.underrunFrames += output.length - copied;
      this.port.postMessage({type: 'observation', ...this.snapshot()});
    }
    return true;
  }
}

registerProcessor('bubo-buffered-fixture-playback', BufferedFixturePlayback);
