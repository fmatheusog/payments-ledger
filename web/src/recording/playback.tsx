// Steps through the recorded order without changing its data or bringing the wallet online.
import { useEffect, useState } from 'react'
import type { RecordingGroups, RecordingRow } from './model.ts'

const groupLabels = {
  posted: 'Posted transfers',
  replies: 'Replies without new journal entries',
}
const baseStepMs = 800

/** Keeps automatic steps quiet and leaves the keyboard on the controls the visitor activated. */
export function PlaybackControls({
  groups,
  selected,
  playing,
  setPlaying,
  select,
}: {
  groups: RecordingGroups
  selected: RecordingRow
  playing: boolean
  setPlaying: (playing: boolean) => void
  select: (number: number) => void
}) {
  const [speed, setSpeed] = useState(1)
  const [notice, setNotice] = useState('')
  const [hasPlayed, setHasPlayed] = useState(false)
  const group = selected.outcome === 'posted' ? 'posted' : 'replies'
  const rows = groups[group]
  const index = rows.findIndex(
    (row) => row.delivery.number === selected.delivery.number,
  )
  const previous = rows[index - 1]?.delivery.number
  const next = rows[index + 1]?.delivery.number
  const first = rows[0]?.delivery.number
  const nextIsLast = index + 2 === rows.length

  useEffect(() => {
    if (!playing || next === undefined) return
    const timer = window.setTimeout(() => {
      select(next)
      if (nextIsLast) {
        setPlaying(false)
        setNotice('Playback reached the end of this group.')
      }
    }, baseStepMs / speed)
    return () => window.clearTimeout(timer)
  }, [playing, next, nextIsLast, select, setPlaying, speed])

  /** Starts or pauses playback. Starting at the end begins that group's recording again. */
  function toggle() {
    if (rows.length < 2) return
    if (playing) {
      setPlaying(false)
      setNotice('Playback paused.')
      return
    }
    if (next === undefined && first !== undefined) select(first)
    setHasPlayed(true)
    setPlaying(true)
    setNotice('')
  }

  /** Selects one recorded request and announces only this deliberate navigation. */
  function step(number: number | undefined) {
    if (number === undefined) return
    setPlaying(false)
    select(number)
    setNotice(`Selected request ${number}.`)
  }

  /** Switches groups only when there is a recorded request to inspect. */
  function changeGroup(value: string) {
    if (value !== 'posted' && value !== 'replies') return
    step(groups[value][0]?.delivery.number)
  }

  return (
    <section
      className="wallet-panel recording-playback"
      aria-label="Recording playback"
    >
      <div className="recording-playback-options">
        <label>
          Playback group
          <select
            value={group}
            onChange={(event) => changeGroup(event.currentTarget.value)}
          >
            <option value="posted" disabled={!groups.posted.length}>
              {groupLabels.posted}
            </option>
            <option value="replies" disabled={!groups.replies.length}>
              {groupLabels.replies}
            </option>
          </select>
        </label>
        <label>
          Speed
          <select
            value={speed}
            onChange={(event) => setSpeed(Number(event.currentTarget.value))}
          >
            <option value="0.5">0.5×</option>
            <option value="1">1×</option>
            <option value="2">2×</option>
          </select>
        </label>
      </div>
      <div className="recording-playback-buttons">
        <button
          type="button"
          onClick={() => step(previous)}
          aria-disabled={previous === undefined}
        >
          Previous
        </button>
        <button type="button" onClick={toggle} aria-disabled={rows.length < 2}>
          {playing ? 'Pause' : 'Play'}
        </button>
        <button
          type="button"
          onClick={() => step(next)}
          aria-disabled={next === undefined}
        >
          Next
        </button>
        <p className="recording-position">
          {index + 1} of {rows.length}
        </p>
      </div>
      <p className="sr-only" aria-live="polite">
        {playing
          ? 'Playback started.'
          : notice || (hasPlayed ? 'Playback paused.' : '')}
      </p>
    </section>
  )
}
