<script setup lang="ts">
import { ref, watchPostEffect } from 'vue'
import type { Snapshot } from './contracts'

const props = defineProps<{ snapshot: Snapshot; firstPlayerId: number }>()
const canvas = ref<HTMLCanvasElement>()

watchPostEffect(() => {
  const view = canvas.value
  const snapshot = props.snapshot
  if (!view) return
  const context = view.getContext('2d')
  if (!context) return

  const cell = Math.max(1, Math.min(42, Math.floor(1000 / snapshot.width)))
  view.width = snapshot.width * cell
  view.height = snapshot.height * cell
  const teamColor = (playerId: number) => playerId === props.firstPlayerId ? '#74d8fa' : '#ffae7a'

  context.fillStyle = '#0c141e'
  context.fillRect(0, 0, view.width, view.height)
  context.strokeStyle = '#233648'
  context.lineWidth = 1
  context.beginPath()
  for (let x = 1; x < snapshot.width; x++) {
    context.moveTo(x * cell + 0.5, 0)
    context.lineTo(x * cell + 0.5, view.height)
  }
  for (let y = 1; y < snapshot.height; y++) {
    context.moveTo(0, y * cell + 0.5)
    context.lineTo(view.width, y * cell + 0.5)
  }
  context.stroke()

  function objectAt(
    object: { position: { x: number; y: number }; direction: number },
    draw: (ctx: CanvasRenderingContext2D) => void,
  ) {
    if (!context) return
    context.save()
    context.translate((object.position.x + 0.5) * cell, (object.position.y + 0.5) * cell)
    context.scale(cell, cell)
    context.rotate(object.direction)
    draw(context)
    context.restore()
  }

  for (const meteor of snapshot.meteorites) {
    objectAt(meteor, ctx => {
      ctx.fillStyle = '#d6a4ed'
      ctx.beginPath()
      ctx.moveTo(.28, -.04)
      ctx.lineTo(.11, -.23)
      ctx.lineTo(-.15, -.17)
      ctx.lineTo(-.25, .08)
      ctx.lineTo(-.03, .24)
      ctx.closePath()
      ctx.fill()
    })
  }
  for (const rocket of snapshot.rockets) {
    objectAt(rocket, ctx => {
      ctx.strokeStyle = teamColor(rocket.ownerPlayerId)
      ctx.lineWidth = .12
      ctx.beginPath()
      ctx.moveTo(-.27, 0)
      ctx.lineTo(.24, 0)
      ctx.stroke()
    })
  }
  for (const ship of snapshot.ships) {
    objectAt(ship, ctx => {
      ctx.fillStyle = ship.isActive ? teamColor(ship.playerId) : '#637181'
      ctx.beginPath()
      ctx.moveTo(.35, 0)
      ctx.lineTo(-.27, -.23)
      ctx.lineTo(-.16, 0)
      ctx.lineTo(-.27, .23)
      ctx.closePath()
      ctx.fill()
      if (ship.isTanker) {
        ctx.fillStyle = '#0c141e'
        ctx.fillRect(-.06, -.06, .12, .12)
      }
    })
  }
})
</script>

<template>
  <canvas ref="canvas" class="battle-canvas" role="img"
    :aria-label="'Карта боя, шаг ' + snapshot.step" :data-step="snapshot.step">
    Поле боя
  </canvas>
</template>
