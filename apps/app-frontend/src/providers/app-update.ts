import { computed, ref } from 'vue'

export const APP_UPDATE_POPUP_DELAY_MS = 24 * 60 * 60 * 1000

const UPDATE_PROMPT_STORAGE_KEY = 'modrinth-app-update-prompt-state'

export interface AppUpdate {
	rid: number
	version: string
	currentVersion?: string
	releaseUrl?: string | null
	channel: AppUpdateChannel
}

export type AppUpdateChannel = 'stable' | 'hotfix'

interface UpdatePromptState {
	version: string
	stage: AppUpdatePromptStage
	actionableSince: number
	lastUserActionAt?: number
	popupShownAt?: number
}

export type AppUpdatePromptStage = 'available' | 'downloaded'

interface AppUpdateActions {
	check?: (channel: AppUpdateChannel) => Promise<AppUpdate | null>
	download?: (channel: AppUpdateChannel) => Promise<void> | void
	install?: (channel: AppUpdateChannel) => Promise<void> | void
	changelog?: () => Promise<void> | void
}

const metered = ref(true)
// 未完成能力探测前一律视为不可用，避免按钮提前可点
const updatesEnabled = ref(false)
/** 能力探测是否已完成；未完成时按钮应保持禁用并提示「检测中」 */
const updatesCapabilityResolved = ref(false)
export const appUpdateTransferChannel = ref<AppUpdateChannel | null>(null)

function createUpdateChannelState() {
	const progress = ref(0)
	const finishedDownloading = ref(false)
	const downloading = ref(false)
	const restarting = ref(false)
	const availableUpdate = ref<AppUpdate | null>(null)
	return {
		progress,
		metered,
		finishedDownloading,
		downloading,
		restarting,
		availableUpdate,
		updateSize: ref<number | null>(null),
		updatesEnabled,
		checking: ref(false),
		updatesCapabilityResolved,
		checkError: ref<string | null>(null),
		transferError: ref<string | null>(null),
		downloadProgress: computed(() => progress.value),
		downloadPercent: computed(() => Math.trunc(progress.value * 100)),
		isVisible: computed(() => !!availableUpdate.value && !restarting.value && updatesEnabled.value),
	}
}

export const appUpdateState = createUpdateChannelState()
export const hotfixUpdateState = createUpdateChannelState()
export const appUpdateChannels = { stable: appUpdateState, hotfix: hotfixUpdateState }

let actions: AppUpdateActions = {}

function getCurrentAppUpdatePromptStage(): AppUpdatePromptStage {
	return appUpdateState.finishedDownloading.value ? 'downloaded' : 'available'
}

function readPromptState(): UpdatePromptState | null {
	try {
		const raw = localStorage.getItem(UPDATE_PROMPT_STORAGE_KEY)
		if (!raw) {
			return null
		}

		const parsed = JSON.parse(raw) as Partial<UpdatePromptState>
		if (!parsed.version || typeof parsed.actionableSince !== 'number') {
			return null
		}

		return {
			...parsed,
			stage: parsed.stage ?? 'available',
		} as UpdatePromptState
	} catch {
		return null
	}
}

function writePromptState(state: UpdatePromptState): void {
	try {
		localStorage.setItem(UPDATE_PROMPT_STORAGE_KEY, JSON.stringify(state))
	} catch (error) {
		console.warn('Failed to persist update prompt state:', error)
	}
}

export function markAppUpdateActionable(
	version: string,
	stage: AppUpdatePromptStage = 'available',
	now = Date.now(),
): void {
	const existing = readPromptState()
	if (existing?.version === version && existing.stage === stage) {
		return
	}

	writePromptState({
		version,
		stage,
		actionableSince: now,
	})
}

export function recordAppUpdateUserAction(
	version = appUpdateState.availableUpdate.value?.version,
	stage: AppUpdatePromptStage = getCurrentAppUpdatePromptStage(),
): void {
	if (!version) {
		return
	}

	const now = Date.now()
	const existing = readPromptState()
	const isSamePrompt = existing?.version === version && existing.stage === stage
	writePromptState({
		version,
		stage,
		actionableSince: isSamePrompt ? existing.actionableSince : now,
		lastUserActionAt: now,
		popupShownAt: isSamePrompt ? existing.popupShownAt : undefined,
	})
}

export function markAppUpdatePopupShown(
	version: string,
	stage: AppUpdatePromptStage = 'available',
	now = Date.now(),
): void {
	const existing = readPromptState()
	const isSamePrompt = existing?.version === version && existing.stage === stage
	writePromptState({
		version,
		stage,
		actionableSince: isSamePrompt ? existing.actionableSince : now,
		lastUserActionAt: isSamePrompt ? existing.lastUserActionAt : undefined,
		popupShownAt: now,
	})
}

export function getNextAppUpdatePopupTime(
	version: string,
	stage: AppUpdatePromptStage = 'available',
): number | null {
	const existing = readPromptState()
	if (existing?.version !== version || existing.stage !== stage || existing.popupShownAt) {
		return null
	}

	return (
		Math.max(existing.actionableSince, existing.lastUserActionAt ?? 0) + APP_UPDATE_POPUP_DELAY_MS
	)
}

export function setAppUpdateActions(nextActions: AppUpdateActions): void {
	actions = nextActions
}

export async function checkForAppUpdate(channel: AppUpdateChannel = 'stable'): Promise<AppUpdate | null> {
	const { checking, checkError } = appUpdateChannels[channel]
	checking.value = true
	checkError.value = null
	try {
		return (await actions.check?.(channel)) ?? null
	} catch (error) {
		checkError.value = error instanceof Error ? error.message : String(error)
		throw error
	} finally {
		checking.value = false
	}
}

export async function downloadAvailableAppUpdate(channel: AppUpdateChannel = 'stable'): Promise<void> {
	if (channel === 'stable') recordAppUpdateUserAction(undefined, 'available')
	await actions.download?.(channel)
}

export async function installAvailableAppUpdate(channel: AppUpdateChannel = 'stable'): Promise<void> {
	if (channel === 'stable') recordAppUpdateUserAction(undefined, 'downloaded')
	await actions.install?.(channel)
}

export async function openAppUpdateChangelog(): Promise<void> {
	recordAppUpdateUserAction()
	await actions.changelog?.()
}
