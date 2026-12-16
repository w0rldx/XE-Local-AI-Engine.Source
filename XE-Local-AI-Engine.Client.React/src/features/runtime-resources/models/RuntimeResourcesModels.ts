import type {
	XeLocalAiEngineClientEndpointsModelFitV1RuntimeResidentKindDto,
	XeLocalAiEngineClientEndpointsModelFitV1RuntimeResidentStateDto,
	XeLocalAiEngineClientEndpointsModelFitV1RuntimeResidentsResponse,
	XeLocalAiEngineClientEndpointsTranscriptionV1TranscriptionBackendDto,
} from "@/core/api/generated";

export type ResidentRuntime = XeLocalAiEngineClientEndpointsModelFitV1RuntimeResidentKindDto;
export type RuntimeResidentState = XeLocalAiEngineClientEndpointsModelFitV1RuntimeResidentStateDto;

// A stable-diffusion.cpp, whisper.cpp or Model Lab worker process the engine holds in memory. Each runtime ejects as a
// whole, so a row carries no role. `modelId` is null while the process is still starting (or whisper is switching
// models); `backend` is only ever set for transcription.
export interface RuntimeResident {
	readonly runtime: ResidentRuntime;
	readonly modelId: string | null;
	readonly state: RuntimeResidentState;
	readonly backend: XeLocalAiEngineClientEndpointsTranscriptionV1TranscriptionBackendDto | null;
	readonly canEject: boolean;
	// GPU memory the Model Lab worker's model allocated at load (torch's own count, not the driver's); null for the other
	// runtimes and before the worker's first Ready.
	readonly vramBytes: number | null;
}

export function toRuntimeResidents(dto: XeLocalAiEngineClientEndpointsModelFitV1RuntimeResidentsResponse): RuntimeResident[] {
	return dto.items.map((item) => ({
		runtime: item.runtime,
		modelId: item.modelId ?? null,
		state: item.state,
		backend: item.backend ?? null,
		canEject: item.canEject,
		vramBytes: item.vramBytes ?? null,
	}));
}
