export interface Player {
  playerId: number
  login: string
  rating: number
}

export interface Rule {
  id: string
  name: string
}

export interface Program {
  versionId: number
  status: 'Admitted' | 'Rejected'
  rejectionReasons: string[]
}

export interface Match {
  battleId: number
  ruleSetId: string
  state: 'Assigned' | 'Running' | 'Completed'
  player1: Player
  player2: Player
  error: string | null
}

export interface Proposal {
  proposalId: number
  ruleSetId: string
  player1Id: number
  player2Id: number
  player1Accepted: boolean
  player2Accepted: boolean
}

export interface Leader extends Player {
  wins: number
  losses: number
  draws: number
}

export interface LobbyView {
  player: Player
  rules: Rule[]
  selectedRules: string[]
  programs: Program[]
  participating: boolean
  proposal: Proposal | null
  battles: Match[]
  leaderboard: Leader[]
}

interface Positioned {
  position: { x: number; y: number }
  direction: number
}

export interface Ship extends Positioned {
  shipId: number
  playerId: number
  fuel: number
  rockets: number
  isTanker: boolean
  isActive: boolean
}

export interface Snapshot {
  width: number
  height: number
  step: number
  status: 'InProgress' | 'Won' | 'Draw'
  winnerPlayerId: number | null
  ships: Ship[]
  rockets: (Positioned & { id: number; ownerPlayerId: number })[]
  meteorites: (Positioned & { id: number })[]
}

export interface BattleEvent {
  kind: string
  playerId: number | null
  shipId: number | null
  objectId: number | null
  rejectionReason: string | null
  secondaryShipId?: number | null
  amount?: number | null
}

export interface BattleResult {
  battleId: number
  winnerPlayerId: number | null
  outcome: 'Won' | 'Draw'
  statistics: {
    steps: number
    executedOrders: number
    rejectedOrders: number
    rocketsFired: number
    shipsDisabled: number
    player1SurvivingShips: number
    player2SurvivingShips: number
  }
  player1RatingBefore: number
  player1RatingAfter: number
  player2RatingBefore: number
  player2RatingAfter: number
}

export interface BattleFrame {
  battleId: number
  snapshot: Snapshot | null
  events: BattleEvent[]
  initial: boolean
  result: BattleResult | null
  error: string | null
}
