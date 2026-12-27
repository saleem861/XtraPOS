import type { DeviceSession } from "../types/setup";
import { deviceHeaders } from "./client";

export interface JaafarSpending {
  capUsd: number;
  spentUsd: number;
  level: "ok" | "warning" | "stopped";
}

export interface JaafarStatus {
  configured: boolean;
  keyHint: string;
  spending: JaafarSpending;
  running: { turnId: string; conversationId: string } | null;
}

export interface JaafarConversation {
  id: string;
  title: string;
  updatedAt: string;
}

export interface JaafarMessage {
  id: number;
  author: "user" | "jaafar";
  body: string;
  createdAt: string;
}

export interface JaafarMemory {
  id: number;
  body: string;
  createdAt: string;
}

export interface JaafarTurn {
  done: boolean;
  step: string;
  message: JaafarMessage | null;
  error: string | null;
}

export class JaafarError extends Error {
  readonly status: number;

  constructor(message: string, status: number) {
    super(message);
    this.status = status;
  }
}

async function call<T>(session: DeviceSession, method: string, path: string, body?: unknown): Promise<T> {
  let response: Response;
  try {
    response = await fetch(`/api/ai/${path}`, {
      method,
      headers: { ...deviceHeaders(session), "Content-Type": "application/json" },
      body: body === undefined ? undefined : JSON.stringify(body),
    });
  } catch {
    throw new JaafarError("لا يوجد اتصال بالإنترنت.", 0);
  }
  if (response.status === 204) return undefined as T;
  const payload = await response.json().catch(() => ({})) as T & { message?: unknown };
  if (!response.ok) throw new JaafarError(typeof payload.message === "string" ? payload.message : "تعذر الاتصال بجعفر.", response.status);
  return payload;
}

/** طلبات شاشة «جعفر» (مدير النظام فقط). */
export function jaafarApi(session: DeviceSession) {
  return {
    status: () => call<JaafarStatus>(session, "GET", "jaafar/status"),
    conversations: async () => (await call<{ conversations: JaafarConversation[] }>(session, "GET", "jaafar/conversations")).conversations,
    messages: async (id: string) => (await call<{ messages: JaafarMessage[] }>(session, "GET", `jaafar/conversations/${id}`)).messages,
    deleteConversation: (id: string) => call<void>(session, "DELETE", `jaafar/conversations/${id}`),
    memories: async () => (await call<{ memories: JaafarMemory[] }>(session, "GET", "jaafar/memories")).memories,
    deleteMemory: (id: number) => call<void>(session, "DELETE", `jaafar/memories/${id}`),
    send: (conversationId: string | null, text: string) =>
      call<{ conversationId: string; turnId: string }>(session, "POST", "jaafar/messages", { conversationId, text }),
    retry: (conversationId: string) =>
      call<{ conversationId: string; turnId: string }>(session, "POST", "jaafar/messages", { conversationId, retry: true }),
    turn: (id: string) => call<JaafarTurn>(session, "GET", `jaafar/turns/${id}`),
    saveCap: async (capUsd: number) => (await call<{ spending: JaafarSpending }>(session, "PUT", "jaafar/cap", { capUsd })).spending,
    saveKey: (apiKey: string) => call<{ keyHint: string }>(session, "PUT", "settings", { apiKey }),
  };
}
