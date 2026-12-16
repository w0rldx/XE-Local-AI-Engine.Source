import { useQuery } from "@tanstack/react-query";

import type { XeLocalAiEngineClientEndpointsModelFitV1RuntimeResourcesResponse } from "@/core/api/generated";
import { getRuntimeResourcesOptions } from "@/core/api/generated/@tanstack/react-query.gen";

// Whole-machine memory as the node samples it live: physical RAM plus one entry per NVIDIA GPU. The bars show the
// entire capacity, not what XE itself holds — other processes count as used too.
export interface MemoryUsage {
	readonly totalBytes: number;
	readonly usedBytes: number;
	readonly availableBytes: number;
}

export interface GpuMemoryUsage extends MemoryUsage {
	readonly index: number;
	readonly utilizationPercent?: number | null;
}

export interface RuntimeResources {
	readonly ram: MemoryUsage;
	// Empty means VRAM usage is UNKNOWN (non-NVIDIA machine or a failed probe), never zero.
	readonly gpus: readonly GpuMemoryUsage[];
}

// A bar at or above this share of its capacity switches to the warning color.
export const HIGH_USAGE_PERCENT = 90;

function toRuntimeResources(dto: XeLocalAiEngineClientEndpointsModelFitV1RuntimeResourcesResponse): RuntimeResources {
	return {
		ram: {
			totalBytes: dto.totalRamBytes,
			usedBytes: Math.max(0, dto.totalRamBytes - dto.availableRamBytes),
			availableBytes: dto.availableRamBytes,
		},
		gpus: dto.gpus.map((gpu) => ({
			index: gpu.index,
			utilizationPercent: gpu.utilizationPercent,
			totalBytes: gpu.totalVramBytes,
			usedBytes: gpu.usedVramBytes,
			availableBytes: gpu.availableVramBytes,
		})),
	};
}

/** Used share of the capacity as a 0-100 integer; 0 for a zero capacity so the bar never divides by zero. */
export function usagePercent(usage: MemoryUsage): number {
	return usage.totalBytes > 0 ? Math.min(100, Math.round((usage.usedBytes / usage.totalBytes) * 100)) : 0;
}

// Poll cadence (ms) for the top-bar gauge. Each node sample spawns nvidia-smi (a console host on Windows), so the gauge
// polls slowly; the node caches its sample for just under this, so several open tabs share one probe. TanStack Query's default `refetchIntervalInBackground: false` pauses the poll while the document
// is hidden.
const runtimeResourcesPollIntervalMs = 15_000;

// Live whole-machine RAM and VRAM. `enabled` keeps a signed-out shell from polling an Operator-only endpoint.
export function useRuntimeResources(enabled = true) {
	return useQuery({
		...getRuntimeResourcesOptions(),
		select: toRuntimeResources,
		enabled,
		refetchInterval: runtimeResourcesPollIntervalMs,
	});
}
