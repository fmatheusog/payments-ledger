/** Defines the wallet operations shared by the live app and a future recorded-demo adapter. */
import type {
  AccountBalance,
  CustomerChoice,
  CustomerTransaction,
  SessionView,
  TransferRequest,
} from './generated/types.gen.ts'

/** A failed request that the UI can classify without displaying raw exception text. */
export type WalletFailure =
  | {
      kind: 'http'
      status: number
      code: string
      requestId?: string
      retryAfterSeconds?: number
    }
  | { kind: 'transport' | 'protocol' }

/** Refusals and availability problems are explicit outcomes. Cancellation still propagates. */
export type WalletResult<T> =
  { ok: true; value: T } | { ok: false; error: WalletFailure }

/** Marks a successful transfer receipt that the server returned from storage. */
export type TransferResult =
  | { ok: true; value: CustomerTransaction; replayed?: true }
  | { ok: false; error: WalletFailure }

/** Describes the operations used by the local transfer flow. */
export interface WalletClient {
  listCustomers(signal?: AbortSignal): Promise<WalletResult<CustomerChoice[]>>
  readSession(signal?: AbortSignal): Promise<WalletResult<SessionView | null>>
  startSession(
    actor: string,
    signal?: AbortSignal,
  ): Promise<WalletResult<SessionView>>
  endSession(actor: string, signal?: AbortSignal): Promise<WalletResult<void>>
  readBalance(
    actor: string,
    signal?: AbortSignal,
  ): Promise<WalletResult<AccountBalance>>
  /** Carries the key created by the review along with the exact confirmed values. */
  sendTransfer(
    actor: string,
    transfer: TransferRequest,
    idempotencyKey: string,
    signal?: AbortSignal,
  ): Promise<TransferResult>
}
