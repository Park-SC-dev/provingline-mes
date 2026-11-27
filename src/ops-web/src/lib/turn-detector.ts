/**
 * End-of-speech detection for the call demo: no button, the phone hears when the person starts and stops talking.
 *
 * It is a plain energy detector, not a speech model. Every frame (about 30 ms) gives the microphone's loudness (RMS, 0..1). A frame is "loud"
 * when it is above both a fixed floor and a few times the room's own noise, which the detector learns while nobody talks. Talking starts
 * after START_MS of loud frames in a row; it ends after END_SILENCE_MS of quiet once there was at least MIN_SPEECH_MS of talk, so a cough or
 * a click alone is never sent. A turn longer than MAX_TURN_MS ends by itself.
 *
 * Known limits (the reasons a real phone line uses a trained voice detector): a loud machine next to the person counts as talk, and a pause
 * longer than END_SILENCE_MS mid-sentence sends half a sentence. The AI does not listen while it speaks (no barge-in).
 */
export const START_MS = 120
export const END_SILENCE_MS = 900
export const MIN_SPEECH_MS = 300
export const MAX_TURN_MS = 30_000
/** Quieter than this is never speech, however still the room. */
export const MIN_LEVEL = 0.015
/** Speech is this many times louder than the learned room noise. */
export const NOISE_RATIO = 3

export type TurnEvent = 'none' | 'start' | 'end' | 'discard'

export class TurnDetector {
  private noise = MIN_LEVEL / NOISE_RATIO
  private loudSince: number | null = null
  private quietSince: number | null = null
  private speechStart: number | null = null
  private speechMs = 0
  private lastAt: number | null = null

  /** True between 'start' and 'end' (or 'discard'). */
  get talking() { return this.speechStart !== null }

  /** The level speech has to pass right now. */
  get threshold() { return Math.max(MIN_LEVEL, this.noise * NOISE_RATIO) }

  /** Feeds one frame: its loudness and the time it was measured (ms). Returns what changed. */
  feed(level: number, at: number): TurnEvent {
    const dt = this.lastAt === null ? 0 : Math.max(0, at - this.lastAt)
    this.lastAt = at
    const loud = level > this.threshold
    if (this.speechStart === null) {
      // Nobody talks: learn the room (slowly, and only from quiet frames, so the start of a word does not raise the bar).
      if (!loud) { this.noise = this.noise * 0.95 + level * 0.05; this.loudSince = null; return 'none' }
      this.loudSince ??= at
      if (at - this.loudSince < START_MS) return 'none'
      this.speechStart = this.loudSince
      this.speechMs = at - this.loudSince
      this.quietSince = null
      return 'start'
    }
    if (loud) { this.speechMs += dt; this.quietSince = null }
    else this.quietSince ??= at
    const over = at - this.speechStart >= MAX_TURN_MS
    if (!over && (this.quietSince === null || at - this.quietSince < END_SILENCE_MS)) return 'none'
    const enough = this.speechMs >= MIN_SPEECH_MS
    this.reset()
    return enough ? 'end' : 'discard'
  }

  /** Back to waiting for talk; the learned room noise is kept. */
  reset() {
    this.loudSince = null
    this.quietSince = null
    this.speechStart = null
    this.speechMs = 0
  }
}

/** The loudness (RMS) of one frame of time-domain samples. */
export function rms(samples: Float32Array) {
  let sum = 0
  for (const s of samples) sum += s * s
  return Math.sqrt(sum / samples.length)
}
