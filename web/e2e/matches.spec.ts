import { expect, test, type Browser, type BrowserContext, type Page } from '@playwright/test'

interface SeenFrame {
  battleId: number
  snapshot: { step: number; ships: { shipId: number; fuel: number; playerId: number; position: { x: number; y: number } }[] } | null
  events: { kind: string; playerId: number | null; rejectionReason: string | null; amount: number | null }[]
}

declare global {
  interface Window { battleFrames: SeenFrame[] }
}

const contexts: BrowserContext[] = []
test.afterEach(async () => { await Promise.all(contexts.splice(0).map(context => context.close())) })

type Agent = 'Штурмовик' | 'Патрульный' | 'Дальний рейд' | 'Перехватчик'

async function newPlayer(browser: Browser, baseURL: string, name: string, program: Agent) {
  const context = await browser.newContext({ baseURL })
  contexts.push(context)
  await context.addInitScript(() => {
    window.battleFrames = []
    const NativeEventSource = window.EventSource
    window.EventSource = class extends NativeEventSource {
      constructor(url: string | URL, options?: EventSourceInit) {
        super(url, options)
        this.addEventListener('battle', event => window.battleFrames.push(JSON.parse(event.data)))
      }
    }
  })
  const page = await context.newPage()
  await page.goto('/')
  await page.getByRole('button', { name: 'Регистрация', exact: true }).click()
  await page.getByLabel('Логин').fill(name)
  await page.getByLabel('Пароль').fill('battle-demo-password')
  await page.getByRole('button', { name: 'Зарегистрироваться' }).click()
  await expect(page.getByRole('heading', { name: 'Лобби' })).toBeVisible()
  await page.getByRole('button', { name: program, exact: true }).click()
  await expect(page.getByText('Допущена')).toBeVisible()
  return page
}

function apply(page: Page) {
  return page.getByRole('button', { name: 'Подать заявку' }).click()
}

function expectVerticalMoves(frames: SeenFrame[], shipIds: number[]) {
  for (const id of shipIds) {
    const positions = frames.flatMap(frame => frame.snapshot?.ships.filter(ship => ship.shipId === id)
      .map(ship => ship.position.y) ?? [])
    expect(positions.some((y, index) => index > 0 && y > positions[index - 1])).toBe(true)
    expect(positions.some((y, index) => index > 0 && y < positions[index - 1])).toBe(true)
  }
}

async function playPair(first: Page, second: Page) {
  await apply(first)
  await expect(first.getByText('Ищем соперника')).toBeVisible()
  await apply(second)
  await Promise.all([first, second].map(page => expect(page).toHaveURL(/\/battles\/\d+$/)))
  expect(second.url()).toBe(first.url())
  return Number(new URL(first.url()).pathname.split('/').at(-1))
}

async function checkResult(page: Page, winner: string) {
  const result = page.getByTestId('result')
  await expect(result.getByRole('heading', { name: 'Победитель · ' + winner })).toBeVisible()
  await expect(result).toContainText('1000 → 1016 (+16)')
  await expect(result).toContainText('1000 → 984 (-16)')
  await expect(result).toContainText('Выпущено ракет')
  return result.innerText()
}

test('two tabs follow one match and reopen its result after reload', async ({ browser, baseURL }) => {
  const first = await newPlayer(browser, baseURL!, 'Vega', 'Штурмовик')
  const second = await newPlayer(browser, baseURL!, 'Altair', 'Патрульный')
  const movement = 'movement = Commands.CheckFuel, Commands.BurnFuel, Commands.Move'
  await first.getByLabel('Правила матча').fill(movement + '\nmovementFuelCost = 2')
  await second.getByLabel('Правила матча').fill('movementFuelCost=2\n\n' + movement)
  await apply(first)
  await expect(first.getByText('Ищем соперника')).toBeVisible()
  await first.getByRole('button', { name: 'Отменить заявку' }).click()
  await expect(first.getByText('Нет активной заявки')).toBeVisible()

  const id = await playPair(first, second)
  await Promise.all([first, second].map(page => expect(page.getByRole('img', { name: /Карта боя/ })).toBeVisible()))
  await first.reload()
  await expect(first).toHaveURL(new RegExp('/battles/' + id + '$'))
  await expect(first.getByTestId('step')).not.toHaveText('0')
  const [firstResult, secondResult] = await Promise.all([checkResult(first, 'Vega'), checkResult(second, 'Vega')])
  expect(firstResult).toBe(secondResult)
  const frames = await second.evaluate(() => window.battleFrames)
  expectVerticalMoves(frames, [10, 11, 20, 21])
  const finalShips = frames.findLast(frame => frame.snapshot)?.snapshot?.ships
  expect(finalShips?.find(ship => ship.shipId === 10)?.fuel).toBe(22)
  const events = frames.flatMap(frame => frame.events)
  const teams = new Set(frames.flatMap(frame => frame.snapshot?.ships.map(ship => ship.playerId) ?? []))
  expect(teams.size).toBe(2)
  expect(frames.find(frame => frame.snapshot)?.snapshot?.step).toBeLessThan(10)
  for (const playerId of teams) {
    const positions = frames.flatMap(frame => frame.snapshot?.ships.filter(ship => ship.playerId === playerId)
      .map(ship => ship.position.x) ?? [])
    expect(new Set(positions).size).toBeGreaterThan(1)
  }
  for (const kind of ['ShipPositionChanged', 'ShipDirectionChanged', 'RocketFired']) {
    expect(new Set(events.filter(event => event.kind === kind).map(event => event.playerId))).toEqual(teams)
  }
  await second.reload()
  expect(await checkResult(second, 'Vega')).toBe(secondResult)
  await first.getByRole('link', { name: 'В лобби' }).click()
  await expect(first.getByRole('link', { name: /Бой №.*Vega.*Altair.*Завершён/ })).toBeVisible()
})

test('four sessions receive isolated updates for two overlapping battles', async ({ browser, baseURL }) => {
  const a = await newPlayer(browser, baseURL!, 'Orion', 'Штурмовик')
  const b = await newPlayer(browser, baseURL!, 'Rigel', 'Патрульный')
  const c = await newPlayer(browser, baseURL!, 'Lyra', 'Патрульный')
  const d = await newPlayer(browser, baseURL!, 'Deneb', 'Штурмовик')
  const firstId = await playPair(a, b)
  const secondId = await playPair(c, d)
  expect(firstId).not.toBe(secondId)

  const pages = [a, b, c, d]
  await Promise.all(pages.map(page => expect(page.getByTestId('step')).toBeVisible()))
  const steps = await Promise.all(pages.map(async page => Number(await page.getByTestId('step').textContent())))
  await Promise.all(pages.map((page, index) => expect.poll(async () =>
    Number(await page.getByTestId('step').textContent())).toBeGreaterThan(steps[index])))
  await Promise.all(pages.map(page => expect(page.getByTestId('result')).toHaveCount(0)))

  const outcomes = await Promise.all([checkResult(a, 'Orion'), checkResult(b, 'Orion'),
    checkResult(c, 'Deneb'), checkResult(d, 'Deneb')])
  expect(outcomes[0]).toBe(outcomes[1])
  expect(outcomes[2]).toBe(outcomes[3])
  expect(outcomes[0]).not.toBe(outcomes[2])

  for (const [index, page] of pages.entries()) {
    const expectedId = index < 2 ? firstId : secondId
    const frames = await page.evaluate(() => window.battleFrames)
    expect([...new Set(frames.map(frame => frame.battleId))]).toEqual([expectedId])
    expect(new Set(frames.flatMap(frame => frame.snapshot ? [frame.snapshot.step] : [])).size).toBeGreaterThan(2)
    const wrongId = index < 2 ? secondId : firstId
    expect((await page.request.get('/api/battles/' + wrongId + '/events')).status()).toBe(404)
  }

  await Promise.all([a.reload(), d.reload()])
  expect(await checkResult(a, 'Orion')).toBe(outcomes[0])
  expect(await checkResult(d, 'Deneb')).toBe(outcomes[3])
})

test('the 40-step League battle runs out of fuel, refuels and wins after the next advance', async ({ browser, baseURL }) => {
  const first = await newPlayer(browser, baseURL!, 'Atlas', 'Штурмовик')
  const second = await newPlayer(browser, baseURL!, 'Sirius', 'Патрульный')
  for (const [page, preset] of [[first, 'Дальний рейд'], [second, 'Перехватчик']] as const) {
    const version = page.getByLabel('Версия агента')
    const original = await version.inputValue()
    await page.getByRole('button', { name: preset, exact: true }).click()
    await expect(page.getByRole('status').filter({ hasText: preset })).toContainText('Допущена')
    await expect(version).not.toHaveValue(original)
    await expect(version).not.toHaveValue('')
  }
  for (const page of [first, second]) {
    await expect(page.getByLabel('Правила матча')).toHaveValue(/Commands.BurnFuel/)
  }
  await playPair(first, second)
  await Promise.all([checkResult(first, 'Atlas'), checkResult(second, 'Atlas')])
  await expect(first.getByTestId('step')).toHaveText('40')
  await expect(first.getByText('Недостаточно топлива', { exact: true })).toBeVisible()
  await expect(first.getByText('+3 от заправщика #11', { exact: true })).toBeVisible()

  const frames = await first.evaluate(() => window.battleFrames)
  expectVerticalMoves(frames, [10, 11, 20, 21])
  const shipAt = (step: number, shipId: number) => frames.find(frame => frame.snapshot?.step === step)
    ?.snapshot?.ships.find(ship => ship.shipId === shipId)
  expect(shipAt(34, 10)).toMatchObject({ fuel: 0 })
  expect(frames.find(frame => frame.snapshot?.step === 35)?.events).toEqual(expect.arrayContaining([
    expect.objectContaining({ kind: 'OrderRejected', rejectionReason: 'InsufficientFuel' }),
  ]))
  expect(shipAt(36, 10)).toMatchObject({ fuel: 3 })
  expect(shipAt(35, 11)).toMatchObject({ fuel: 28 })
  expect(shipAt(36, 11)).toMatchObject({ fuel: 25 })
  expect(shipAt(37, 10)).toMatchObject({ fuel: 2, position: { x: 5, y: 5 } })
})
