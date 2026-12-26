<script setup lang="ts">
import { computed, onMounted, onUnmounted, ref } from 'vue'
import BattleCanvas from './BattleCanvas.vue'
import { ApiError, api } from './api'
import type { BattleEvent, BattleFrame, BattleResult, Match, Snapshot } from './contracts'

const props = defineProps<{ battleId: number }>()
const emit = defineEmits<{ signedOut: [] }>()
const match = ref<Match>()
const snapshot = ref<Snapshot>()
const events = ref<BattleEvent[]>([])
const result = ref<BattleResult>()
const error = ref('')
const connection = ref<'connecting' | 'waiting' | 'live' | 'offline' | 'finished' | 'unavailable'>('connecting')
const connectionText = {
  connecting: 'Подключение',
  waiting: 'Ожидаем запуска',
  live: 'В эфире',
  offline: 'Связь потеряна · восстановление',
  finished: 'Бой завершён',
  unavailable: 'Бой недоступен',
}
const eventNames: Record<string, string> = {
  BattleObjectsCreated: 'Флотилии готовы', BattleStarted: 'Бой начался',
  OrderReceived: 'Получен приказ', OrderRejected: 'Приказ отклонён',
  ShipPositionChanged: 'Корабль переместился', ShipDirectionChanged: 'Корабль повернул',
  RocketFired: 'Ракета выпущена', FuelTransferred: 'Топливо передано',
  MeteoriteSpawned: 'Появился метеорит', MeteoriteMoved: 'Метеорит переместился',
  CollisionDetected: 'Столкновение', ShipDisabled: 'Корабль выведен из строя',
  WinnerDetermined: 'Победитель определён', BattleDrawn: 'Ничья',
}

const players = computed(() => match.value ? [match.value.player1, match.value.player2] : [])
const winner = computed(() => players.value.find(player => player.playerId === result.value?.winnerPlayerId))
const eventLog = computed(() => [...events.value].reverse())
const statistics = computed(() => {
  const stats = result.value?.statistics
  return stats ? [
    ['Шаги', stats.steps],
    ['Исполнено приказов', stats.executedOrders],
    ['Отклонено приказов', stats.rejectedOrders],
    ['Выпущено ракет', stats.rocketsFired],
    ['Выведено из строя', stats.shipsDisabled],
    ['Уцелело у ' + players.value[0]?.login, stats.player1SurvivingShips],
    ['Уцелело у ' + players.value[1]?.login, stats.player2SurvivingShips],
  ] : []
})
const ratings = computed(() => result.value ? [
  [result.value.player1RatingBefore, result.value.player1RatingAfter],
  [result.value.player2RatingBefore, result.value.player2RatingAfter],
] : [])

let active = true
let stream: EventSource | undefined
let retryTimer: ReturnType<typeof setTimeout>

function stop() {
  active = false
  clearTimeout(retryTimer)
  stream?.close()
}

function retry(state: 'waiting' | 'offline') {
  connection.value = state
  stream?.close()
  stream = undefined
  retryTimer = setTimeout(connect, 600)
}

function fail(message: string) {
  stop()
  connection.value = 'unavailable'
  error.value = message
}

function receive(frame: BattleFrame) {
  if (frame.battleId !== props.battleId) return
  if (frame.snapshot) snapshot.value = frame.snapshot
  events.value = [...(frame.initial ? [] : events.value), ...frame.events].slice(-60)
  connection.value = 'live'
  if (frame.error) fail(frame.error)
  if (frame.result) {
    result.value = frame.result
    connection.value = 'finished'
    stop()
  }
}

async function connect() {
  try {
    const current = await api.battle(props.battleId)
    if (!active) return
    match.value = current
    if (current.error) {
      fail(current.error)
    } else if (current.state === 'Assigned') {
      retry('waiting')
    } else {
      const feed = api.feed(props.battleId)
      stream = feed
      feed.addEventListener('battle', event => {
        if (active && stream === feed) receive(JSON.parse((event as MessageEvent<string>).data))
      })
      feed.onerror = () => {
        if (active && stream === feed) retry('offline')
      }
    }
  } catch (reason) {
    if (!active) return
    if (reason instanceof ApiError && reason.status === 401) emit('signedOut')
    else if (reason instanceof ApiError && reason.status === 404) fail(reason.message)
    else retry('offline')
  }
}

onMounted(connect)
onUnmounted(stop)
</script>

<template>
  <RouterLink class="back-link" to="/">← В лобби</RouterLink>
  <div class="page-title">
    <div>
      <h1>Бой №{{ battleId }}</h1>
      <p v-if="match" class="muted">{{ match.player1.login }} · {{ match.player2.login }}</p>
    </div>
    <span class="connection" :class="connection" role="status">{{ connectionText[connection] }}</span>
  </div>
  <p v-if="error" class="error" role="alert">{{ error }}</p>

  <div v-if="match" class="battle-layout">
    <div class="stack">
      <section class="panel stage">
        <div class="stage-head">
          <h2>Поле боя</h2>
          <strong v-if="snapshot">Шаг <span data-testid="step">{{ snapshot.step }}</span></strong>
        </div>
        <BattleCanvas v-if="snapshot" :snapshot="snapshot" :first-player-id="match.player1.playerId" />
        <p v-else class="empty-stage">{{ connectionText[connection] }}</p>
        <div class="legend">
          <span class="blue">{{ match.player1.login }}</span><span class="orange">{{ match.player2.login }}</span>
          <span class="violet">Метеориты</span>
        </div>
      </section>
      <section v-if="snapshot" class="panel stack">
        <h2>Флотилии</h2>
        <div class="table-wrap">
          <table>
            <thead><tr><th>Корабль</th><th>Команда</th><th>Топливо</th><th>Ракеты</th><th>Статус</th></tr></thead>
            <tbody><tr v-for="ship in snapshot.ships" :key="ship.shipId">
              <th scope="row">#{{ ship.shipId }}{{ ship.isTanker ? ' · Заправщик' : '' }}</th>
              <td>{{ players.find(player => player.playerId === ship.playerId)?.login }}</td>
              <td>{{ ship.fuel }}</td><td>{{ ship.rockets }}</td><td>{{ ship.isActive ? 'В строю' : 'Выведен' }}</td>
            </tr></tbody>
          </table>
        </div>
      </section>
    </div>

    <aside class="stack">
      <section v-if="result" class="panel result stack" data-testid="result">
        <h2>{{ result.outcome === 'Draw' ? 'Ничья' : 'Победитель · ' + winner?.login }}</h2>
        <dl class="stats">
          <div v-for="[label, value] in statistics" :key="label"><dt>{{ label }}</dt><dd>{{ value }}</dd></div>
        </dl>
        <h3>Изменение Elo</h3>
        <dl class="stats">
          <div v-for="([before, after], index) in ratings" :key="players[index].playerId">
            <dt>{{ players[index].login }}</dt>
            <dd>{{ before }} → {{ after }} <small>({{ after > before ? '+' : '' }}{{ after - before }})</small></dd>
          </div>
        </dl>
      </section>
      <section class="panel stack">
        <h2>События боя</h2>
        <p v-if="!eventLog.length" class="muted">Ожидаем события с сервера.</p>
        <ol v-else class="event-log" aria-label="Последние события">
          <li v-for="(event, index) in eventLog" :key="index">
            {{ eventNames[event.kind] ?? event.kind }}
            <small v-if="event.shipId != null">#{{ event.shipId }}</small>
            <small v-if="event.kind === 'FuelTransferred' && event.amount != null">
              +{{ event.amount }} от заправщика #{{ event.secondaryShipId }}
            </small>
            <small v-if="event.rejectionReason">
              {{ event.rejectionReason === 'InsufficientFuel' ? 'Недостаточно топлива' : event.rejectionReason }}
            </small>
          </li>
        </ol>
      </section>
    </aside>
  </div>
</template>
