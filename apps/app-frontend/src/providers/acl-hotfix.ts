import { invoke } from '@tauri-apps/api/core'
import { readonly, ref } from 'vue'

import type { AppUpdate, AppUpdateChannel } from './app-update'

interface AclHotfix {
	version: string
	baseVersion: string
	notes: string | null
	releaseUrl: string
}

export type HotfixCheckResult =
	| { status: 'unsupported' | 'unavailable' | 'failed' }
	| { status: 'available'; hotfix: AclHotfix }

interface AclUpdateCheck {
	hotfix: HotfixCheckResult | null
	stableUpdate: AppUpdate | null
	hotfixUpdate: AppUpdate | null
	preferredChannel: AppUpdateChannel | null
	stableCheckFailed: boolean
}

const state = ref<HotfixCheckResult | { status: 'idle' }>({ status: 'idle' })

export const aclHotfixState = readonly(state)

export function setAclHotfixState(result: HotfixCheckResult): void {
	state.value = result
}

export function checkAclUpdates(scope: AppUpdateChannel | 'automatic'): Promise<AclUpdateCheck | null> {
	return invoke('check_acl_updates', { scope })
}
