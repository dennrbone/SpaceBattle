import { createApp } from 'vue'
import { createRouter, createWebHistory } from 'vue-router'
import App from './App.vue'
import BattleScreen from './BattleScreen.vue'
import LobbyScreen from './LobbyScreen.vue'
import './style.css'

const router = createRouter({
  history: createWebHistory(),
  routes: [
    { path: '/', component: LobbyScreen },
    { path: '/battles/:battleId(\\d+)', component: BattleScreen, props: route => ({ battleId: Number(route.params.battleId) }) },
    { path: '/:pathMatch(.*)*', redirect: '/' },
  ],
})

createApp(App).use(router).mount('#app')
