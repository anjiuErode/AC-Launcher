<script setup lang="ts">
import { Button, defineMessages, ProgressBar, useFormatBytes, useVIntl } from '@modrinth/ui'
import { getVersion } from '@tauri-apps/api/app'
import { openUrl } from '@tauri-apps/plugin-opener'
import { computed, onBeforeUnmount, onMounted, ref, watch } from 'vue'

import { aclHotfixState } from '@/providers/acl-hotfix'
import {
	appUpdateState,
	appUpdateTransferChannel,
	checkForAppUpdate,
	downloadAvailableAppUpdate,
	hotfixUpdateState,
	installAvailableAppUpdate,
} from '@/providers/app-update'

const { formatMessage } = useVIntl()
const formatBytes = useFormatBytes()

const messages = defineMessages({
	appName: {
		id: 'app.settings.about.app-name',
		defaultMessage: 'ACL Launcher',
	},
	appSubtitle: {
		id: 'app.settings.about.app-subtitle',
		defaultMessage: 'AnjiuCraftLauncher · built for the Yingzhou guild',
	},
	versionTitle: {
		id: 'app.settings.about.version-title',
		defaultMessage: 'Version',
	},
	checkUpdate: {
		id: 'app.settings.about.check-update',
		defaultMessage: 'Check for stable updates',
	},
	checking: {
		id: 'app.settings.about.checking',
		defaultMessage: 'Checking…',
	},
	upToDate: {
		id: 'app.settings.about.up-to-date',
		defaultMessage: 'You are on the latest version.',
	},
	updateFound: {
		id: 'app.settings.about.update-found',
		defaultMessage: 'Version {version} is available.',
	},
	detectTimeout: {
		id: 'app.settings.about.detect-timeout',
		defaultMessage: 'Update channel detection timed out. Restart ACL and try again.',
	},
	detecting: {
		id: 'app.settings.about.detecting',
		defaultMessage: 'Detecting the update channel…',
	},
	updateDisabled: {
		id: 'app.settings.about.update-disabled',
		defaultMessage: 'This build has no update channel configured.',
	},
	updateFailed: {
		id: 'app.settings.about.update-failed',
		defaultMessage: 'Could not reach the update server. Try again later.',
	},
	downloadUpdate: {
		id: 'app.settings.about.download-update',
		defaultMessage: 'Download update',
	},
	downloadSize: {
		id: 'app.settings.about.download-size',
		defaultMessage: 'Size {size}',
	},
	downloading: {
		id: 'app.settings.about.downloading',
		defaultMessage: 'Downloading…',
	},
	restartInstall: {
		id: 'app.settings.about.restart-install',
		defaultMessage: 'Restart and install',
	},
	downloadedHint: {
		id: 'app.settings.about.downloaded-hint',
		defaultMessage: 'Update downloaded. Restart to install it.',
	},
	hotfixTitle: {
		id: 'app.settings.about.hotfix-title',
		defaultMessage: 'Hotfixes',
	},
	checkHotfix: {
		id: 'app.settings.about.check-hotfix',
		defaultMessage: 'Check for hotfixes',
	},
	hotfixChecking: {
		id: 'app.settings.about.hotfix-checking',
		defaultMessage: 'Checking for hotfixes…',
	},
	hotfixUnavailable: {
		id: 'app.settings.about.hotfix-unavailable',
		defaultMessage: 'No hotfix is available for this version.',
	},
	hotfixUnsupported: {
		id: 'app.settings.about.hotfix-unsupported',
		defaultMessage: 'Hotfix checks are unavailable in this build.',
	},
	hotfixFailed: {
		id: 'app.settings.about.hotfix-failed',
		defaultMessage: 'Could not check for hotfixes. Try again later.',
	},
	hotfixAvailable: {
		id: 'app.settings.about.hotfix-available',
		defaultMessage: 'Hotfix {version} is available for {baseVersion}.',
	},
	openHotfix: {
		id: 'app.settings.about.open-hotfix',
		defaultMessage: 'View hotfix',
	},
	downloadHotfix: {
		id: 'app.settings.about.download-hotfix',
		defaultMessage: 'Download hotfix',
	},
	hotfixReady: {
		id: 'app.settings.about.hotfix-ready',
		defaultMessage: 'Hotfix downloaded. It will apply when ACL closes.',
	},
	restartForHotfix: {
		id: 'app.settings.about.hotfix-restart-now',
		defaultMessage: 'Restart now',
	},
	hotfixTransferFailed: {
		id: 'app.settings.about.hotfix-transfer-failed',
		defaultMessage: 'Could not download or install the hotfix. Try again.',
	},
	hotfixOpenFailed: {
		id: 'app.settings.about.hotfix-open-failed',
		defaultMessage: 'Could not open the hotfix release page.',
	},
	contributorsTitle: {
		id: 'app.settings.about.contributors-title',
		defaultMessage: 'Contributors',
	},
	contributorAnjiuRole: {
		id: 'app.settings.about.contributor-anjiu-role',
		defaultMessage: 'Founder, product and design',
	},
	contributorAiRole: {
		id: 'app.settings.about.contributor-ai-role',
		defaultMessage: 'AI model — launcher rewrite and features',
	},
	contributorCodexRole: {
		id: 'app.settings.about.contributor-codex-role',
		defaultMessage: 'Hotfix channel and release verification',
	},
	maintainerTitle: {
		id: 'app.settings.about.maintainer-title',
		defaultMessage: 'Maintainer',
	},
	creditsTitle: {
		id: 'app.settings.about.credits-title',
		defaultMessage: 'Credits',
	},
	creditsBody: {
		id: 'app.settings.about.credits-body',
		defaultMessage:
			'Built on the open-source Modrinth launcher core and Tauri, together with every upstream dependency and its maintainers.',
	},
	brandTitle: {
		id: 'app.settings.about.brand-title',
		defaultMessage: 'Brand',
	},
	brandBody: {
		id: 'app.settings.about.brand-body',
		defaultMessage: 'Yingzhou Guild · ANJIU · © 2026',
	},
})

const version = ref('')

// 全部来自共享更新状态：与主界面自动检查是同一个任务，不会重复下载
const updatesEnabled = computed(() => appUpdateState.updatesEnabled.value)
const capabilityResolved = computed(() => appUpdateState.updatesCapabilityResolved.value)
// 本地 IPC 正常应在毫秒级返回；超过 5 秒视为探测异常，避免永远停在"检测中"
const capabilityTimedOut = ref(false)
let capabilityTimer: ReturnType<typeof setTimeout> | null = null
const checking = computed(() => appUpdateState.checking.value)
const downloading = computed(() => appUpdateState.downloading.value)
const downloaded = computed(() => appUpdateState.finishedDownloading.value)
const restarting = computed(() => appUpdateState.restarting.value)
const progress = computed(() => appUpdateState.progress.value)
const available = computed(() => appUpdateState.availableUpdate.value)
const stableSize = computed(() => appUpdateState.updateSize.value)
const checkError = computed(() => appUpdateState.checkError.value)
const stableTransferError = computed(() => appUpdateState.transferError.value)
const hotfixChecking = computed(() => hotfixUpdateState.checking.value)
const hotfixAvailable = computed(() => hotfixUpdateState.availableUpdate.value)
const hotfixDownloading = computed(() => hotfixUpdateState.downloading.value)
const hotfixDownloaded = computed(() => hotfixUpdateState.finishedDownloading.value)
const hotfixRestarting = computed(() => hotfixUpdateState.restarting.value)
const hotfixProgress = computed(() => hotfixUpdateState.progress.value)
const hotfixSize = computed(() => hotfixUpdateState.updateSize.value)
const hotfixTransferError = computed(() => hotfixUpdateState.transferError.value)
const hotfixOpenFailed = ref(false)
const hotfixStatus = computed(() => {
	if (hotfixChecking.value) return formatMessage(messages.hotfixChecking)
	const result = aclHotfixState.value
	switch (result.status) {
		case 'available':
			return formatMessage(messages.hotfixAvailable, {
				version: result.hotfix.version,
				baseVersion: result.hotfix.baseVersion,
			})
		case 'failed':
			return formatMessage(messages.hotfixFailed)
		case 'unavailable':
			return formatMessage(messages.hotfixUnavailable)
		case 'unsupported':
			return formatMessage(messages.hotfixUnsupported)
		default:
			return capabilityResolved.value && !updatesEnabled.value
				? formatMessage(messages.hotfixUnsupported)
				: null
	}
})

/** 手动检查的结果文案；null 表示本次尚未检查 */
const manualResult = ref<string | null>(null)
const manualResultIsError = ref(false)

onMounted(async () => {
	version.value = await getVersion().catch(() => '')
	capabilityTimer = setTimeout(() => {
		if (!capabilityResolved.value) capabilityTimedOut.value = true
	}, 5000)
})

onBeforeUnmount(() => {
	if (capabilityTimer) clearTimeout(capabilityTimer)
})

// 探测到时提前清掉计时器，避免超时提示在已就绪后闪一下
watch(capabilityResolved, (resolved) => {
	if (resolved && capabilityTimer) {
		clearTimeout(capabilityTimer)
		capabilityTimer = null
	}
})

function setResult(message: string, isError = false) {
	manualResult.value = message
	manualResultIsError.value = isError
}

async function checkNow() {
	// 还没探测完就别让点：此时 updatesEnabled 仍是初值 false，
	// 直接提示「未接入更新通道」会误导
	if (!capabilityResolved.value) return
	if (!updatesEnabled.value) {
		setResult(formatMessage(messages.updateDisabled), true)
		return
	}

	manualResult.value = null
	try {
		const update = await checkForAppUpdate()
		if (!update) {
			setResult(formatMessage(messages.upToDate))
			return
		}
		setResult(formatMessage(messages.updateFound, { version: update.version }))
	} catch {
		setResult(formatMessage(messages.updateFailed), true)
	}
}

async function downloadNow() {
	manualResult.value = null
	try {
		await downloadAvailableAppUpdate()
	} catch {
		setResult(formatMessage(messages.updateFailed), true)
	}
}

async function installNow() {
	manualResult.value = null
	try {
		await installAvailableAppUpdate()
	} catch {
		setResult(formatMessage(messages.updateFailed), true)
	}
}

async function checkHotfixNow() {
	await checkForAppUpdate('hotfix').catch(() => undefined)
}

function downloadHotfixNow() {
	return downloadAvailableAppUpdate('hotfix')
}

function installHotfixNow() {
	return installAvailableAppUpdate('hotfix')
}

watch(aclHotfixState, () => {
	hotfixOpenFailed.value = false
})

async function openHotfix() {
	const result = aclHotfixState.value
	if (result.status !== 'available') return
	hotfixOpenFailed.value = false
	try {
		await openUrl(result.hotfix.releaseUrl)
	} catch {
		hotfixOpenFailed.value = aclHotfixState.value === result
	}
}
</script>

<template>
	<div class="flex flex-col gap-6">
		<div class="flex flex-col gap-1">
			<h2 class="m-0 text-lg font-semibold text-contrast">
				{{ formatMessage(messages.appName) }}
			</h2>
			<p class="m-0 text-sm text-secondary">{{ formatMessage(messages.appSubtitle) }}</p>
		</div>

		<section class="flex flex-col gap-2.5" data-update-channel="stable">
			<h3 class="m-0 text-base font-semibold text-contrast">
				{{ formatMessage(messages.versionTitle) }}
			</h3>
			<div class="flex flex-wrap items-center gap-3">
				<span class="rounded-lg bg-bg-raised px-3 py-1.5 font-mono text-sm text-contrast">
					v{{ version || '—' }}
				</span>
				<Button :disabled="!capabilityResolved || checking" @click="checkNow">
					{{ checking ? formatMessage(messages.checking) : formatMessage(messages.checkUpdate) }}
				</Button>
			</div>

			<p v-if="!capabilityResolved" class="m-0 text-sm text-secondary">
				{{
					capabilityTimedOut
						? formatMessage(messages.detectTimeout)
						: formatMessage(messages.detecting)
				}}
			</p>
			<p
				v-else-if="manualResult"
				class="m-0 text-sm"
				:class="manualResultIsError ? 'text-red' : 'text-secondary'"
			>
				{{ manualResult }}
			</p>
			<p v-else-if="checkError" class="m-0 text-sm text-red">{{ checkError }}</p>

			<template v-if="available">
				<div class="flex flex-wrap items-center gap-3">
					<Button v-if="!downloaded" :disabled="!!appUpdateTransferChannel" @click="downloadNow">
						{{
							downloading
								? formatMessage(messages.downloading)
								: formatMessage(messages.downloadUpdate)
						}}
					</Button>
					<Button v-else :disabled="restarting" @click="installNow">
						{{ formatMessage(messages.restartInstall) }}
					</Button>
					<span v-if="downloaded" class="text-sm text-secondary">
						{{ formatMessage(messages.downloadedHint) }}
					</span>
					<span v-else-if="stableSize !== null" class="text-sm text-secondary">
						{{ formatMessage(messages.downloadSize, { size: formatBytes(stableSize) }) }}
					</span>
				</div>
				<ProgressBar v-if="downloading" :progress="progress" />
			</template>
			<p v-if="stableTransferError" class="m-0 text-sm text-red" role="status">
				{{ formatMessage(messages.updateFailed) }}
			</p>
		</section>

		<section class="flex flex-col gap-2.5" data-update-channel="hotfix">
			<h3 class="m-0 text-base font-semibold text-contrast">
				{{ formatMessage(messages.hotfixTitle) }}
			</h3>
			<p
				v-if="hotfixStatus"
				class="m-0 text-sm"
				:class="!hotfixChecking && aclHotfixState.status === 'failed' ? 'text-red' : 'text-secondary'"
				role="status"
			>
				{{ hotfixStatus }}
			</p>
			<p
				v-if="aclHotfixState.status === 'available' && aclHotfixState.hotfix.notes"
				class="m-0 whitespace-pre-line break-words text-sm text-secondary"
			>
				{{ aclHotfixState.hotfix.notes }}
			</p>
			<div class="flex flex-wrap items-center gap-3">
				<Button
					:disabled="
						!updatesEnabled ||
						hotfixChecking ||
						aclHotfixState.status === 'unsupported'
					"
					@click="checkHotfixNow"
				>
					{{ formatMessage(hotfixChecking ? messages.hotfixChecking : messages.checkHotfix) }}
				</Button>
				<Button v-if="aclHotfixState.status === 'available'" @click="openHotfix">
					{{ formatMessage(messages.openHotfix) }}
				</Button>
				<template v-if="hotfixAvailable">
					<Button
						v-if="!hotfixDownloaded"
						:disabled="!!appUpdateTransferChannel"
						@click="downloadHotfixNow"
					>
						{{ formatMessage(hotfixDownloading ? messages.downloading : messages.downloadHotfix) }}
					</Button>
					<Button v-else :disabled="hotfixRestarting" @click="installHotfixNow">
						{{ formatMessage(messages.restartForHotfix) }}
					</Button>
					<span v-if="hotfixDownloaded" class="text-sm text-secondary">
						{{ formatMessage(messages.hotfixReady) }}
					</span>
					<span v-else-if="hotfixSize !== null" class="text-sm text-secondary">
						{{ formatMessage(messages.downloadSize, { size: formatBytes(hotfixSize) }) }}
					</span>
				</template>
			</div>
			<ProgressBar v-if="hotfixDownloading" :progress="hotfixProgress" />
			<p v-if="hotfixTransferError" class="m-0 text-sm text-red" role="status">
				{{ formatMessage(messages.hotfixTransferFailed) }}
			</p>
			<p v-if="hotfixOpenFailed" class="m-0 text-sm text-red" role="status">
				{{ formatMessage(messages.hotfixOpenFailed) }}
			</p>
		</section>

		<div class="flex flex-col gap-2.5">
			<h3 class="m-0 text-base font-semibold text-contrast">
				{{ formatMessage(messages.contributorsTitle) }}
			</h3>
			<ul class="m-0 flex list-none flex-col gap-1 p-0 text-sm">
				<li class="text-primary">
					安九
					<span class="text-secondary">— {{ formatMessage(messages.contributorAnjiuRole) }}</span>
				</li>
				<li class="text-primary">
					大肥鱼（AI 模型 · DeepSeek-V4.1-Flash）
					<span class="text-secondary">— {{ formatMessage(messages.contributorAiRole) }}</span>
				</li>
				<li class="text-primary">
					大肥龙（Codex）
					<span class="text-secondary">— {{ formatMessage(messages.contributorCodexRole) }}</span>
				</li>
			</ul>
		</div>

		<div class="flex flex-col gap-2.5">
			<h3 class="m-0 text-base font-semibold text-contrast">
				{{ formatMessage(messages.maintainerTitle) }}
			</h3>
			<p class="m-0 text-sm text-primary">安九</p>
		</div>

		<div class="flex flex-col gap-2.5">
			<h3 class="m-0 text-base font-semibold text-contrast">
				{{ formatMessage(messages.creditsTitle) }}
			</h3>
			<p class="m-0 text-sm text-secondary">{{ formatMessage(messages.creditsBody) }}</p>
		</div>

		<div class="flex flex-col gap-2.5">
			<h3 class="m-0 text-base font-semibold text-contrast">
				{{ formatMessage(messages.brandTitle) }}
			</h3>
			<p class="m-0 text-sm text-secondary">{{ formatMessage(messages.brandBody) }}</p>
		</div>
	</div>
</template>
