// CI must reject new and deleted files as well as edits to a tracked contract.
import { execFileSync } from 'node:child_process'
import { existsSync } from 'node:fs'

const directory = 'src/api/generated'
const changes = execFileSync(
  'git',
  ['status', '--porcelain', '--untracked-files=all', '--', directory],
  { encoding: 'utf8' },
).trimEnd()

if (!existsSync(`${directory}/types.gen.ts`) || changes) {
  console.error(
    'The OpenAPI types are stale. Run pnpm generate and commit the generated files.',
  )
  if (changes) console.error(changes)
  process.exitCode = 1
}
