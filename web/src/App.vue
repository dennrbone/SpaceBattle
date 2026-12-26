<script setup lang="ts">
import { onMounted, ref } from 'vue'
import { ApiError, api } from './api'
import type { LobbyView } from './contracts'

const lobby = ref<LobbyView>()
const ready = ref(false)
const busy = ref(false)
const mode = ref<'login' | 'register'>('login')
const login = ref('')
const password = ref('')
const error = ref('')

async function restore() {
  error.value = ''
  try {
    lobby.value = await api.lobby()
  } catch (reason) {
    if (!(reason instanceof ApiError && reason.status === 401)) {
      error.value = reason instanceof Error ? reason.message : String(reason)
    }
  } finally {
    ready.value = true
  }
}

async function authenticate() {
  busy.value = true
  error.value = ''
  try {
    if (mode.value === 'register') {
      await api.register(login.value.trim(), password.value)
      mode.value = 'login'
    }
    await api.login(login.value.trim(), password.value)
    password.value = ''
    await restore()
  } catch (reason) {
    error.value = reason instanceof Error ? reason.message : String(reason)
  } finally {
    busy.value = false
  }
}

async function logout() {
  try {
    await api.logout()
    lobby.value = undefined
  } catch (reason) {
    error.value = reason instanceof Error ? reason.message : String(reason)
  }
}

onMounted(restore)
</script>

<template>
  <header class="topbar">
    <div class="topbar-inner">
      <RouterLink class="brand" to="/" aria-label="SpaceBattle — лобби">
        <span class="brand-mark" aria-hidden="true">✦</span> SpaceBattle
      </RouterLink>
      <div v-if="lobby" class="account">
        <span>{{ lobby.player.login }}</span>
        <button type="button" class="quiet" @click="logout">Выйти</button>
      </div>
    </div>
  </header>

  <main class="shell">
    <p v-if="!ready" role="status">Подключение к серверу…</p>
    <template v-else-if="lobby">
      <p v-if="error" class="error" role="alert">{{ error }}</p>
      <RouterView v-slot="{ Component, route }">
        <component :is="Component" :key="route.path" :initial-lobby="lobby"
          @lobby-updated="lobby = $event" @signed-out="lobby = undefined" />
      </RouterView>
    </template>
    <div v-else class="auth-layout">
      <div class="auth-intro">
        <h1>Космические<br>флотилии</h1>
        <p>Загрузите C#-агента, найдите соперника и наблюдайте за боем на сервере.</p>
      </div>
      <section class="panel auth-panel">
        <div class="switcher" aria-label="Учётная запись">
          <button type="button" :aria-pressed="mode === 'login'" @click="mode = 'login'; error = ''">Вход</button>
          <button type="button" :aria-pressed="mode === 'register'" @click="mode = 'register'; error = ''">Регистрация</button>
        </div>
        <h2>{{ mode === 'login' ? 'Вход в игру' : 'Создать аккаунт' }}</h2>
        <form class="stack" @submit.prevent="authenticate">
          <label>Логин<input v-model="login" required autocomplete="username"></label>
          <label>Пароль<input v-model="password" type="password" required
            :autocomplete="mode === 'login' ? 'current-password' : 'new-password'"></label>
          <p v-if="error" class="error" role="alert">{{ error }}</p>
          <button class="primary" :disabled="busy">{{ mode === 'login' ? 'Войти' : 'Зарегистрироваться' }}</button>
        </form>
      </section>
    </div>
  </main>
</template>
