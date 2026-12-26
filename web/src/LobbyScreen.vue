<script setup lang="ts">
import { computed, onMounted, onUnmounted, ref } from 'vue'
import { useRouter } from 'vue-router'
import { ApiError, api } from './api'
import type { LobbyView, Match, Program } from './contracts'

const props = defineProps<{ initialLobby: LobbyView }>()
const emit = defineEmits<{ lobbyUpdated: [LobbyView]; signedOut: [] }>()
const router = useRouter()
const lobby = ref(props.initialLobby)
const duelRules = [
  'movement = Commands.Move',
  'shipCollision = Destroy',
].join('\n')
const leagueRules = [
  'movement = Commands.CheckFuel, Commands.BurnFuel, Commands.Move',
  'movementFuelCost = 1',
  'shipCollision = Bounce',
  'refuelEnabled = true',
  'maxFuelTransfer = 3',
  'allowDeclineOnRatingGap = true',
].join('\n')
const rulesStorageKey = 'spacebattle.text-rules.' + props.initialLobby.player.playerId
const ruleText = ref(sessionStorage.getItem(rulesStorageKey) ?? duelRules)
const latestAdmitted = (view: LobbyView) => view.programs.findLast(program => program.status === 'Admitted')?.versionId
const versionId = ref(latestAdmitted(lobby.value))
const validation = ref<Program | undefined>(lobby.value.programs.at(-1))
const checkedExample = ref('')
const busy = ref(false)
const error = ref('')
const offline = ref(false)
let refreshTimer: ReturnType<typeof setTimeout> | undefined
let revision = 0
let mounted = true

const admitted = computed(() => lobby.value.programs.filter(program => program.status === 'Admitted'))
const matches = computed(() => [...lobby.value.battles].reverse())
const proposal = computed(() => lobby.value.proposal)
const accepted = computed(() => proposal.value?.player1Id === lobby.value.player.playerId
  ? proposal.value.player1Accepted : proposal.value?.player2Accepted)
const opponent = computed(() => {
  const id = proposal.value?.player1Id === lobby.value.player.playerId ? proposal.value?.player2Id : proposal.value?.player1Id
  return lobby.value.leaderboard.find(player => player.playerId === id)?.login
})

function status(match: Match) {
  if (match.error) return 'Прерван'
  return { Assigned: 'Готовится', Running: 'Идёт бой', Completed: 'Завершён' }[match.state]
}

async function refresh(afterApply = false) {
  const request = ++revision
  try {
    const next = await api.lobby()
    if (!mounted || request !== revision) return
    const assigned = next.battles.find(match => !lobby.value.battles.some(old => old.battleId === match.battleId))
    const wasWaiting = lobby.value.participating || afterApply
    offline.value = false
    lobby.value = next
    emit('lobbyUpdated', next)
    if (wasWaiting && assigned) await router.push('/battles/' + assigned.battleId)
  } catch (reason) {
    if (!mounted || request !== revision) return
    if (reason instanceof ApiError && reason.status === 401) emit('signedOut')
    else offline.value = true
  }
}

async function run(action: () => Promise<unknown>, afterApply = false) {
  busy.value = true
  error.value = ''
  ++revision
  try {
    await action()
    await refresh(afterApply)
  } catch (reason) {
    if (reason instanceof ApiError && reason.status === 401) emit('signedOut')
    else error.value = reason instanceof Error ? reason.message : String(reason)
  } finally {
    busy.value = false
  }
}

function selectAgent(agent: string, name: string, example: string) {
  if (ruleText.value === duelRules || ruleText.value === leagueRules) ruleText.value = example
  versionId.value = undefined
  validation.value = undefined
  checkedExample.value = ''
  return run(async () => {
    validation.value = await api.selectAgent(agent)
    if (validation.value.status === 'Admitted') {
      versionId.value = validation.value.versionId
      checkedExample.value = name
    }
  })
}

function apply() {
  const version = versionId.value
  const draft = ruleText.value
  if (busy.value || lobby.value.participating || !draft.trim() || version === undefined) return
  return run(async () => {
    await api.apply(draft, version)
    sessionStorage.setItem(rulesStorageKey, draft)
  }, true)
}

async function poll() {
  if (!busy.value) await refresh()
  if (mounted) refreshTimer = setTimeout(poll, 800)
}

onMounted(poll)
onUnmounted(() => {
  mounted = false
  clearTimeout(refreshTimer)
})
</script>

<template>
  <div class="page-title">
    <div>
      <h1>Лобби</h1>
      <p class="muted">Рейтинг <strong class="accent">{{ lobby.player.rating }}</strong></p>
    </div>
    <span v-if="offline" class="connection offline" role="status">Связь потеряна · восстановление</span>
  </div>
  <p v-if="error" class="error" role="alert">{{ error }}</p>

  <div class="lobby-grid">
    <section class="panel stack">
      <h2>Агент</h2>
      <div>
        <p class="muted">Выберите агента. Сервер проверит код и установит новую версию для заявки.</p>
        <p v-if="lobby.participating" class="muted">Отмените заявку, чтобы выбрать другого агента.</p>
        <div class="actions">
          <button type="button" class="secondary" :disabled="busy || lobby.participating" @click="selectAgent('assault', 'Штурмовик', duelRules)">Штурмовик</button>
          <button type="button" class="secondary" :disabled="busy || lobby.participating" @click="selectAgent('patrol', 'Патрульный', duelRules)">Патрульный</button>
        </div>
      </div>
      <div>
        <p class="muted">40 ходов · Манёвры и дозаправка в Лиге</p>
        <div class="actions">
          <button type="button" class="secondary" :disabled="busy || lobby.participating" @click="selectAgent('endurance', 'Дальний рейд', leagueRules)">Дальний рейд</button>
          <button type="button" class="secondary" :disabled="busy || lobby.participating" @click="selectAgent('interceptor', 'Перехватчик', leagueRules)">Перехватчик</button>
        </div>
      </div>
      <div v-if="validation" role="status" class="notice" :class="{ rejected: validation.status === 'Rejected' }">
        <span v-if="checkedExample">{{ checkedExample }} · </span>
        Версия №{{ validation.versionId }} · {{ validation.status === 'Admitted' ? 'Допущена' : 'Отклонена' }}
        <ul v-if="validation.rejectionReasons.length">
          <li v-for="reason in validation.rejectionReasons" :key="reason">{{ reason }}</li>
        </ul>
      </div>
    </section>

    <section class="panel stack">
      <h2>Подбор соперника</h2>
      <form class="stack" @submit.prevent="apply">
        <label>Версия агента
          <select v-model="versionId" :disabled="lobby.participating || !admitted.length">
            <option :value="undefined" disabled>{{ admitted.length ? 'Выберите допущенную версию' : 'Нет допущенной версии' }}</option>
            <option v-for="program in admitted" :key="program.versionId" :value="program.versionId">
              Версия №{{ program.versionId }}
            </option>
          </select>
        </label>
        <label>
          Правила матча
          <textarea v-model="ruleText" :disabled="busy || lobby.participating" rows="10" spellcheck="false"
            aria-describedby="rules-help"></textarea>
        </label>
        <p id="rules-help" class="muted">
          Одно правило на строку в формате <code>параметр = значение</code>. Команды движения разделяйте запятыми.
          Для подбора отправьте сопернику тот же набор правил.
        </p>
        <button v-if="!lobby.participating" class="primary" :disabled="busy || !ruleText.trim() || versionId === undefined">
          Подать заявку
        </button>
        <button v-else type="button" class="secondary" :disabled="busy" @click="run(api.cancel)">Отменить заявку</button>
      </form>
      <div v-if="proposal" class="notice stack" role="status">
        <span>Предложение боя: {{ opponent }} · {{ lobby.rules.find(rule => rule.id === proposal?.ruleSetId)?.name ?? 'Текстовые правила' }}</span>
        <span v-if="accepted">Ожидаем согласие соперника</span>
        <div class="actions">
          <button class="primary" :disabled="busy || accepted" @click="run(() => api.decide(proposal!.proposalId, true), true)">Принять</button>
          <button class="secondary" :disabled="busy" @click="run(() => api.decide(proposal!.proposalId, false))">Отказаться</button>
        </div>
      </div>
      <p v-else-if="lobby.participating" class="notice" role="status">Ищем соперника</p>
      <p v-else class="muted">Нет активной заявки</p>
    </section>

    <section class="panel stack">
      <h2>Мои матчи</h2>
      <p v-if="!matches.length" class="muted">Матч появится после подбора соперника.</p>
      <ul v-else class="match-list">
        <li v-for="match in matches" :key="match.battleId">
          <RouterLink :to="'/battles/' + match.battleId">
            <span><strong>Бой №{{ match.battleId }}</strong><small>{{ match.player1.login }} · {{ match.player2.login }}</small></span>
            <span class="match-state">{{ status(match) }}</span>
          </RouterLink>
        </li>
      </ul>
    </section>

    <section class="panel stack">
      <h2>Рейтинг игроков</h2>
      <div class="table-wrap">
        <table>
          <thead><tr><th>Игрок</th><th>Elo</th><th>Победы</th><th>Поражения</th><th>Ничьи</th></tr></thead>
          <tbody><tr v-for="player in lobby.leaderboard" :key="player.playerId">
            <th scope="row">{{ player.login }}</th><td>{{ player.rating }}</td>
            <td>{{ player.wins }}</td><td>{{ player.losses }}</td><td>{{ player.draws }}</td>
          </tr></tbody>
        </table>
      </div>
    </section>
  </div>
</template>
