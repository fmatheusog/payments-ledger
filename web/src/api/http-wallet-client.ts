/** Implements the wallet contract using the browser's same-origin session. */
import type {
  AccountBalance,
  CustomerChoice,
  CustomerEntry,
  CustomerStatementPage,
  CustomerTransaction,
  SessionChoice,
  SessionView,
} from './generated/types.gen.ts'
import type { WalletClient, WalletResult } from './wallet-client.ts'

const sessionPath = '/api/v1/session'
const protocolError = { ok: false, error: { kind: 'protocol' } } as const

/** Creates a live client. Fetch can be supplied so tests exercise the wire behavior. */
export function createHttpWalletClient(
  fetcher: typeof fetch = fetch,
): WalletClient {
  /** Keeps an unavailable connection distinct from a refusal returned by the Ledger. */
  async function request(
    path: string,
    init: RequestInit,
  ): Promise<WalletResult<Response>> {
    let response: Response
    try {
      response = await fetcher(path, {
        ...init,
        credentials: 'same-origin',
        redirect: 'error',
      })
    } catch (error) {
      if (init.signal?.aborted) throw error
      return { ok: false, error: { kind: 'transport' } }
    }

    if (response.ok) return { ok: true, value: response }

    const body = await readJson(response, init.signal ?? undefined)
    const problem = body.ok ? body.value : undefined
    const code =
      isRecord(problem) && typeof problem.code === 'string'
        ? problem.code
        : 'http_error'
    const requestId =
      isRecord(problem) && typeof problem.requestId === 'string'
        ? problem.requestId
        : undefined
    const retryAfter = retryDelay(response, code)
    return {
      ok: false,
      error: {
        kind: 'http',
        status: response.status,
        code,
        requestId,
        ...(retryAfter === undefined ? {} : { retryAfterSeconds: retryAfter }),
      },
    }
  }

  /** Validates the shape consumed by the view before handing it a success. */
  async function read<T>(
    path: string,
    init: RequestInit,
    status: number,
    isResource: (value: unknown) => value is T,
  ): Promise<WalletResult<T>> {
    const result = await request(path, init)
    if (!result.ok) return result
    return readResource(result.value, status, isResource, init.signal)
  }

  return {
    listCustomers: (signal) =>
      read('/api/v1/customers', { signal }, 200, isCustomerList),
    async readSession(signal) {
      // Bootstrap and recovery read the active actor without sending a stale actor header.
      const result = await read(sessionPath, { signal }, 200, isSession)
      if (
        !result.ok &&
        result.error.kind === 'http' &&
        result.error.status === 401 &&
        result.error.code === 'session_required'
      ) {
        return { ok: true, value: null }
      }
      return result
    },
    startSession(actor, signal) {
      const choice: SessionChoice = { actor }
      return read(sessionPath, jsonPost(choice, signal), 200, isSession)
    },
    async endSession(actor, signal) {
      const result = await request(sessionPath, {
        method: 'DELETE',
        headers: { 'Expected-Actor': actor },
        signal,
      })
      if (!result.ok) return result
      return result.value.status === 204
        ? { ok: true, value: undefined }
        : protocolError
    },
    readBalance: (actor, signal) =>
      read(
        '/api/v1/account',
        { headers: { 'Expected-Actor': actor }, signal },
        200,
        isAccount,
      ),
    readStatement(actor, cursor, signal) {
      const query =
        cursor === undefined ? '' : `?${new URLSearchParams({ cursor })}`
      return read(
        `/api/v1/account/entries${query}`,
        { headers: { 'Expected-Actor': actor }, signal },
        200,
        isStatementPage,
      )
    },
    async readTransaction(actor, transactionId, signal) {
      const result = await read(
        `/api/v1/transactions/${encodeURIComponent(transactionId)}`,
        { headers: { 'Expected-Actor': actor }, signal },
        200,
        isTransaction,
      )
      return result.ok && result.value.id !== transactionId
        ? protocolError
        : result
    },
    async sendTransfer(actor, transfer, idempotencyKey, signal) {
      // The caller owns retries. One POST can return the original or a stored receipt.
      const result = await request(
        '/api/v1/transfers',
        jsonPost(transfer, signal, {
          'Expected-Actor': actor,
          'Idempotency-Key': idempotencyKey,
        }),
      )
      if (!result.ok) return result

      const receipt = await readResource(
        result.value,
        201,
        isTransaction,
        signal,
      )
      if (
        receipt.ok &&
        result.value.headers.get('Idempotency-Replayed') === 'true'
      ) {
        return { ...receipt, replayed: true }
      }
      return receipt
    },
  }
}

/** Accepts only short delay hints on responses that permit the same request to be sent again. */
function retryDelay(response: Response, code: string): number | undefined {
  if (
    !(response.status === 409 && code === 'request_in_progress') &&
    !(response.status === 429 && code === 'transfer_queue_full') &&
    !(response.status === 503 && code === 'database_busy')
  ) {
    return undefined
  }
  const delay = response.headers.get('Retry-After')
  if (delay === null || !/^[0-9]+$/.test(delay)) return undefined
  const seconds = Number(delay)
  return seconds <= 60 ? seconds : undefined
}

/** Checks status and shape before a resource or its response metadata can reach the view. */
async function readResource<T>(
  response: Response,
  status: number,
  isResource: (value: unknown) => value is T,
  signal?: AbortSignal | null,
): Promise<WalletResult<T>> {
  if (response.status !== status) return protocolError
  const body = await readJson(response, signal ?? undefined)
  if (!body.ok) return body
  return isResource(body.value)
    ? { ok: true, value: body.value }
    : protocolError
}

/** Encodes a POST and adds operation-specific headers. The browser supplies the origin. */
function jsonPost(
  body: SessionChoice | Parameters<WalletClient['sendTransfer']>[1],
  signal?: AbortSignal,
  headers?: Record<string, string>,
): RequestInit {
  return {
    method: 'POST',
    headers: { 'Content-Type': 'application/json', ...headers },
    body: JSON.stringify(body),
    signal,
  }
}

/** Distinguishes a lost response body from a response that was received but is not JSON. */
async function readJson(
  response: Response,
  signal?: AbortSignal,
): Promise<WalletResult<unknown>> {
  try {
    return { ok: true, value: await response.json() }
  } catch (error) {
    if (signal?.aborted) throw error
    return error instanceof SyntaxError
      ? protocolError
      : { ok: false, error: { kind: 'transport' } }
  }
}

/** Narrows an unknown response before inspecting properties. */
function isRecord(value: unknown): value is Record<string, unknown> {
  return value !== null && typeof value === 'object'
}

/** Validates the fields used to select a public customer. */
function isCustomerList(value: unknown): value is CustomerChoice[] {
  return (
    Array.isArray(value) &&
    value.every(
      (item: unknown) =>
        isRecord(item) &&
        typeof item.code === 'string' &&
        typeof item.name === 'string',
    )
  )
}

/** Validates the identity shown by the local customer and operator pickers. */
function isSession(value: unknown): value is SessionView {
  return (
    isRecord(value) &&
    typeof value.actor === 'string' &&
    typeof value.name === 'string' &&
    (value.role === 'customer' || value.role === 'operator')
  )
}

/** Verifies that the API balance can be represented exactly as whole cents. */
function isAccount(value: unknown): value is AccountBalance {
  return (
    isRecord(value) &&
    isWholeNumber(value.balanceCents) &&
    value.balanceCents >= 0
  )
}

/** Keeps the statement page bound to the server's immutable rows and decimal continuation token. */
function isStatementPage(value: unknown): value is CustomerStatementPage {
  if (
    !isRecord(value) ||
    !Array.isArray(value.items) ||
    !value.items.every(isTransaction)
  )
    return false
  const cursor = value.nextCursor
  return (
    cursor === null ||
    (typeof cursor === 'string' &&
      /^[1-9][0-9]{0,18}$/.test(cursor) &&
      (cursor.length < 19 || cursor <= '9223372036854775807'))
  )
}

/** Checks the fields used by a statement line and a confirmed transfer receipt. */
function isTransaction(value: unknown): value is CustomerTransaction {
  return (
    isRecord(value) &&
    typeof value.id === 'string' &&
    typeof value.kind === 'string' &&
    typeof value.description === 'string' &&
    typeof value.businessDate === 'string' &&
    /^\d{4}-\d{2}-\d{2}$/.test(value.businessDate) &&
    typeof value.createdAt === 'string' &&
    !Number.isNaN(Date.parse(value.createdAt)) &&
    isEntry(value.entry) &&
    (value.counterpartyName === null ||
      typeof value.counterpartyName === 'string')
  )
}

/** Checks the exact integer fields of the customer's own ledger entry. */
function isEntry(value: unknown): value is CustomerEntry {
  return (
    isRecord(value) &&
    isWholeNumber(value.id) &&
    isWholeNumber(value.amountCents) &&
    isWholeNumber(value.balanceAfterCents) &&
    value.balanceAfterCents >= 0
  )
}

/** JavaScript can display these monetary values without losing a cent. */
function isWholeNumber(value: unknown): value is number {
  return typeof value === 'number' && Number.isSafeInteger(value)
}
