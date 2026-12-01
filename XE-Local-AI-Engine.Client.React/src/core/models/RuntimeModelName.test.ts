import { describe, expect, it } from "vitest";

import { runtimeIdOf, withoutRuntimeScheme } from "@/core/models/RuntimeModelName";

describe("RuntimeModelName", () => {
	it("reads the runtime id of a node-run routing id and strips the same scheme", () => {
		expect(runtimeIdOf("rt:vllm/qwen3-4b")).toBe("vllm");
		expect(runtimeIdOf("rt:llamacpp/org/Tiny-GGUF:Q4_K_M")).toBe("llamacpp");
		expect(withoutRuntimeScheme("rt:llamacpp/org/Tiny-GGUF:Q4_K_M")).toBe("org/Tiny-GGUF:Q4_K_M");
	});

	it("names no runtime for a bare id or an external model's id", () => {
		expect(runtimeIdOf("qwen3-4b")).toBeUndefined();
		expect(runtimeIdOf("ext:lan/qwen3")).toBeUndefined();
		expect(withoutRuntimeScheme("ext:lan/qwen3")).toBe("ext:lan/qwen3");
	});
});
