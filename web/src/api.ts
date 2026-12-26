import type { LobbyView, Match, Program } from './contracts'

export class ApiError extends Error {
  constructor(public readonly status: number, message: string) {
    super(message)
  }
}

async function request<T>(path: string, method: 'GET' | 'POST' = 'GET', body?: object): Promise<T> {
  const response = await fetch('/api' + path, {
    method,
    headers: method === 'POST' ? { 'Content-Type': 'application/json', 'X-SpaceBattle': '1' } : {},
    body: body === undefined ? undefined : JSON.stringify(body),
    cache: 'no-store',
  })
  if (!response.ok) {
    const error = await response.json().catch(() => null)
    const fallback: Record<number, string> = {
      401: 'Проверьте логин и пароль или войдите снова.',
      404: 'Бой недоступен.',
    }
    throw new ApiError(response.status, fallback[response.status] ?? error?.message ?? 'Запрос не выполнен.')
  }
  return response.status === 204 ? undefined as T : response.json()
}

export const api = {
  lobby: () => request<LobbyView>('/lobby'),
  register: (login: string, password: string) => request('/register', 'POST', { login, password }),
  login: (login: string, password: string) => request('/login', 'POST', { login, password }),
  logout: () => request('/logout', 'POST'),
  selectAgent: (agent: string) => request<Program>('/programs', 'POST', { agent }),
  apply: (rulesText: string, programVersionId: number) =>
    request('/participation', 'POST', { rulesText, programVersionId }),
  cancel: () => request('/participation/cancel', 'POST'),
  decide: (id: number, accept: boolean) => request('/proposals/' + id, 'POST', { accept }),
  battle: (id: number) => request<Match>('/battles/' + id),
  feed: (id: number) => new EventSource('/api/battles/' + id + '/events'),
}
