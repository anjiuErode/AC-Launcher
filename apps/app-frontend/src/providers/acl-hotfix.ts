import { invoke } from '@tauri-apps/api/core'
import { readonly, ref } from 'vue'

import type { AppUpdate } from './app-update'

interface AclHotfix {
	version: string
	baseVersion: string
	notes: string | null
	releaseUrl: string
}

type HotfixCheckResult =
	| { status: 'unsupported' | 'unavailable' | 'failed' }
	| { status: 'available'; hotfix: AclHotfix }

interface AclUpdateCheck {
	hotfix: HotfixCheckResult
	update: AppUpdate | null
}

const state = ref<HotfixCheckResult | { status: 'idle' | 'checking' }>({ status: 'idle' })

export const aclHotfixState = readonly(state)

export async function checkAclUpdates(): Promise<AclUpdateCheck | null> {
	state.value = { status: 'checking' }
	try {
		const result = await invoke<AclUpdateCheck | null>('check_acl_updates')
		state.value = result?.hotfix ?? { status: 'unsupported' }
		return result
	} catch (error) {
		state.value = { status: 'failed' }
		throw error
	}
}
