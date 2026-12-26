import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { flushPromises, mount, type VueWrapper } from '@vue/test-utils'
import { createMemoryHistory, createRouter } from 'vue-router'
import { ApiError, api } from './api'
import BattleScreen from './BattleScreen.vue'
import LobbyScreen from './LobbyScreen.vue'
import type { BattleFrame, BattleResult, LobbyView, Match, Snapshot } from './contracts'

vi.mock('./api', async importOriginal => {
  const { ApiError } = await importOriginal<typeof import('./api')>()
  return { ApiError, api: {
    lobby: vi.fn(), selectAgent: vi.fn(), apply: vi.fn(), cancel: vi.fn(), decide: vi.fn(),
    battle: vi.fn(), feed: vi.fn(),
  } }
})

const a = { playerId: 1, login: 'Vega', rating: 1000 }
const b = { playerId: 2, login: 'Altair', rating: 1000 }
const match: Match = { battleId: 6, ruleSetId: 'duel', state: 'Running', player1: a, player2: b, error: null }
const lobby: LobbyView = {
  player: a,
  rules: [{ id: 'duel', name: 'Дуэль' }, { id: 'league', name: 'Лига' }],
  selectedRules: [],
  programs: [],
  participating: false,
  proposal: null,
  battles: [],
  leaderboard: [{ ...a, wins: 0, losses: 0, draws: 0 }, { ...b, wins: 0, losses: 0, draws: 0 }],
}
const admitted = { versionId: 5, status: 'Admitted' as const, rejectionReasons: [] }
const click = (wrapper: VueWrapper, name: string) => wrapper.findAll('button').find(button => button.text() === name)!

function snapshot(step: number): Snapshot {
  return {
    width: 10, height: 7, step, status: 'InProgress', winnerPlayerId: null,
    ships: [
      { shipId: 10, playerId: 1, position: { x: step, y: 1 }, direction: 0, fuel: 8, rockets: 1, isTanker: false, isActive: true },
      { shipId: 20, playerId: 2, position: { x: 7, y: 1 }, direction: Math.PI, fuel: 7, rockets: 0, isTanker: true, isActive: true },
    ],
    rockets: [{ id: 2, ownerPlayerId: 1, position: { x: 3, y: 2 }, direction: Math.PI / 2 }],
    meteorites: [{ id: 3, position: { x: 5, y: 4 }, direction: Math.PI / 4 }],
  }
}

function frame(input: Partial<BattleFrame>): BattleFrame {
  return { battleId: 6, initial: false, snapshot: null, events: [], result: null, error: null, ...input }
}

class Feed extends EventTarget {
  close = vi.fn()
  onerror?: () => void

  send(input: Partial<BattleFrame>) {
    this.dispatchEvent(new MessageEvent('battle', { data: JSON.stringify(frame(input)) }))
  }
}

const result: BattleResult = {
  battleId: 6,
  outcome: 'Won',
  winnerPlayerId: 1,
  statistics: {
    steps: 9, executedOrders: 5, rejectedOrders: 1, rocketsFired: 2,
    shipsDisabled: 2, player1SurvivingShips: 2, player2SurvivingShips: 0,
  },
  player1RatingBefore: 1000, player1RatingAfter: 1016, player2RatingBefore: 1000, player2RatingAfter: 984,
}

let wrapper: VueWrapper
let router: ReturnType<typeof createRouter>

beforeEach(async () => {
  vi.resetAllMocks()
  sessionStorage.clear()
  router = createRouter({
    history: createMemoryHistory(),
    routes: [
      { path: '/', component: LobbyScreen },
      { path: '/battles/:battleId', component: BattleScreen },
    ],
  })
  await router.push('/')
})

afterEach(() => {
  wrapper?.unmount()
  vi.restoreAllMocks()
  vi.useRealTimers()
})

describe('lobby', () => {
  it('starts idle and displays rejection reasons for invalid source', async () => {
    const rejected = { versionId: 4, status: 'Rejected' as const, rejectionReasons: ['CS1002: ; expected'] }
    vi.mocked(api.lobby).mockResolvedValue(lobby)
    vi.mocked(api.selectAgent).mockResolvedValue(rejected)
    wrapper = mount(LobbyScreen, { props: { initialLobby: lobby }, global: { plugins: [router] } })
    await flushPromises()
    expect(wrapper.text()).toContain('Нет активной заявки')
    expect(click(wrapper, 'Подать заявку').attributes('disabled')).toBeDefined()
    await click(wrapper, 'Штурмовик').trigger('click')
    await flushPromises()
    expect(api.selectAgent).toHaveBeenCalledWith('assault')
    expect(wrapper.text()).toContain('Версия №4 · Отклонена')
    expect(wrapper.text()).toContain(rejected.rejectionReasons[0])
    expect(click(wrapper, 'Подать заявку').attributes('disabled')).toBeDefined()
  })

  it('uploads an admitted version, applies selected rules and cancels while waiting', async () => {
    vi.mocked(api.lobby)
      .mockResolvedValueOnce(lobby)
      .mockResolvedValueOnce({ ...lobby, programs: [admitted] })
      .mockResolvedValueOnce({ ...lobby, programs: [admitted], participating: true })
      .mockResolvedValue({ ...lobby, programs: [admitted] })
    vi.mocked(api.selectAgent).mockResolvedValue(admitted)
    wrapper = mount(LobbyScreen, { props: { initialLobby: lobby }, global: { plugins: [router] } })
    await flushPromises()
    await click(wrapper, 'Дальний рейд').trigger('click')
    await flushPromises()
    expect(wrapper.text()).toContain('Версия №5 · Допущена')
    vi.mocked(api.apply).mockRejectedValueOnce(new ApiError(400, 'Неизвестный параметр'))
    await wrapper.get('textarea').setValue('unknown = 1')
    await wrapper.get('form').trigger('submit')
    await flushPromises()
    expect(wrapper.text()).toContain('Неизвестный параметр')
    expect(api.apply).toHaveBeenLastCalledWith('unknown = 1', 5)
    await wrapper.get('textarea').setValue('movement = Commands.Move')
    await wrapper.get('form').trigger('submit')
    await flushPromises()
    expect(api.apply).toHaveBeenLastCalledWith('movement = Commands.Move', 5)
    expect(wrapper.text()).toContain('Ищем соперника')
    await click(wrapper, 'Отменить заявку').trigger('click')
    await flushPromises()
    expect(api.cancel).toHaveBeenCalledOnce()
    expect(wrapper.text()).toContain('Нет активной заявки')
  })

  it('accepts a proposal and navigates to the assigned battle while retaining both match links', async () => {
    const pending = { ...lobby, programs: [admitted], participating: true, battles: [match], proposal: {
      proposalId: 3, ruleSetId: 'duel', player1Id: 1, player2Id: 2, player1Accepted: false, player2Accepted: true,
    } }
    vi.mocked(api.lobby).mockResolvedValueOnce(pending).mockResolvedValue({
      ...pending, participating: false, proposal: null, battles: [match, { ...match, battleId: 7 }],
    })
    wrapper = mount(LobbyScreen, { props: { initialLobby: pending }, global: { plugins: [router] } })
    await flushPromises()
    expect(wrapper.text()).toContain('Предложение боя: Altair')
    await click(wrapper, 'Принять').trigger('click')
    await flushPromises()
    expect(api.decide).toHaveBeenCalledWith(3, true)
    expect(router.currentRoute.value.path).toBe('/battles/7')
    expect(wrapper.find('[href="/battles/6"]').exists()).toBe(true)
    expect(wrapper.find('[href="/battles/7"]').exists()).toBe(true)
  })
})

describe('battle', () => {
  let first: Feed
  let context: Record<string, ReturnType<typeof vi.fn>>

  async function open() {
    context = Object.fromEntries(
      ['fillRect', 'beginPath', 'moveTo', 'lineTo', 'stroke', 'save', 'translate', 'scale', 'rotate', 'restore', 'closePath', 'fill']
        .map(method => [method, vi.fn()]),
    )
    vi.spyOn(HTMLCanvasElement.prototype, 'getContext').mockReturnValue(context as unknown as CanvasRenderingContext2D)
    first = new Feed()
    vi.mocked(api.battle).mockResolvedValue(match)
    vi.mocked(api.feed).mockReturnValue(first as unknown as EventSource)
    wrapper = mount(BattleScreen, { props: { battleId: 6 }, global: { plugins: [router] } })
    await flushPromises()
  }

  it('redraws server positions and headings and ignores frames of another battle', async () => {
    await open()
    first.send({ initial: true, snapshot: snapshot(1) })
    await flushPromises()
    expect(wrapper.get('canvas').attributes('data-step')).toBe('1')
    expect(context.translate).toHaveBeenCalledWith(63, 63)
    expect(context.rotate).toHaveBeenCalledWith(Math.PI)
    expect(context.rotate).toHaveBeenCalledWith(Math.PI / 4)
    expect(context.rotate).toHaveBeenCalledWith(Math.PI / 2)

    first.send({ battleId: 8, snapshot: snapshot(2) })
    await flushPromises()
    expect(wrapper.get('canvas').attributes('data-step')).toBe('1')
    first.send({ snapshot: snapshot(2), events: [{ kind: 'RocketFired', shipId: 10, playerId: 1, objectId: 2, rejectionReason: null }] })
    await flushPromises()
    expect(wrapper.get('canvas').attributes('data-step')).toBe('2')
    expect(context.translate).toHaveBeenCalledWith(105, 63)
    expect(wrapper.text()).toContain('Ракета выпущена')
  })

  it('keeps the previous field during a disconnect and resets the event stream on reconnect', async () => {
    vi.useFakeTimers()
    await open()
    first.send({ initial: true, snapshot: snapshot(1),
      events: [{ kind: 'BattleStarted', playerId: null, shipId: null, objectId: null, rejectionReason: null }] })
    await flushPromises()
    const second = new Feed()
    vi.mocked(api.feed).mockReturnValue(second as unknown as EventSource)
    first.onerror?.()
    await flushPromises()
    expect(first.close).toHaveBeenCalledOnce()
    expect(wrapper.text()).toContain('Связь потеряна')
    expect(wrapper.get('canvas').attributes('data-step')).toBe('1')
    await vi.advanceTimersByTimeAsync(600)
    second.send({ initial: true, snapshot: snapshot(5) })
    await flushPromises()
    expect(api.battle).toHaveBeenCalledTimes(2)
    expect(wrapper.text()).toContain('В эфире')
    expect(wrapper.text()).not.toContain('Бой начался')
    expect(wrapper.get('canvas').attributes('data-step')).toBe('5')
  })

  it.each([
    [result, 'Победитель · Vega', '1000 → 1016 (+16)'],
    [{ ...result, outcome: 'Draw' as const, winnerPlayerId: null, player1RatingAfter: 1000 }, 'Ничья', '1000 → 1000 (0)'],
  ])('shows the outcome, statistics and rating from the server', async (outcome, heading, rating) => {
    await open()
    first.send({ initial: true, snapshot: snapshot(9), result: outcome })
    await flushPromises()
    const panel = wrapper.get('[data-testid=result]')
    expect(panel.get('h2').text()).toBe(heading)
    expect(panel.text()).toContain('Выпущено ракет')
    expect(panel.text()).toContain(rating)
    expect(wrapper.text()).toContain('Бой завершён')
    expect(first.close).toHaveBeenCalledOnce()
  })
})
