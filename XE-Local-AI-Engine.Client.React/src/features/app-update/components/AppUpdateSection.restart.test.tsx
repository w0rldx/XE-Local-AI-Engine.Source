// @vitest-environment jsdom

import "@/i18n";

import { MantineProvider } from "@mantine/core";
import { QueryClient, QueryClientProvider } from "@tanstack/react-query";
import { act, cleanup, fireEvent, render, screen, waitFor } from "@testing-library/react";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";

const baseStatus = {
	currentVersion: "0.1.0",
	availableVersion: "0.1.1",
	updateAvailable: true,
	isConfigured: true,
	isDesktop: true,
	checkStatus: "ready",
	lastCheckedUtc: 1_700_000_000_000,
};
const statusQuery = vi.hoisted(() => vi.fn());
const applyResult = vi.hoisted(() => vi.fn());

vi.mock("@/core/api/generated/@tanstack/react-query.gen", () => ({
	getAppReleaseNotesQueryKey: () => [{ _id: "getAppReleaseNotes" }],
	getAppUpdateStatusQueryKey: vi.fn((options) => [{ _id: "getAppUpdateStatus", query: options?.query }]),
	getAppUpdateStatusOptions: vi.fn((options) => ({
		queryKey: [{ _id: "getAppUpdateStatus", query: options?.query }],
		queryFn: statusQuery,
	})),
	applyAppUpdateMutation: vi.fn(() => ({ mutationFn: applyResult })),
}));

// This file is about the restart polling, so the channel picker is stubbed out rather than fed a fixture and a
// channel mutation it would never use. AppUpdateChannelSelector.test.tsx covers the real one against MSW.
vi.mock("@/features/app-update/components/AppUpdateChannelSelector", () => ({
	AppUpdateChannelSelector: () => null,
}));

vi.mock("@/core/api/generated/sdk.gen", () => ({ getAppUpdateStatus: vi.fn() }));

import { getAppUpdateStatus } from "@/core/api/generated/sdk.gen";
import { testMantineTheme } from "@/test/MantineTestRender";

import { AppUpdateSection } from "./AppUpdateSection";

describe("AppUpdateSection restart polling", () => {
	beforeEach(() => {
		statusQuery.mockReset().mockResolvedValue(baseStatus);
		applyResult.mockReset().mockResolvedValue({ applying: true, targetVersion: "0.1.1" });
		Object.defineProperty(window, "matchMedia", {
			writable: true,
			value: vi.fn().mockImplementation((query: string) => ({
				matches: false,
				media: query,
				onchange: null,
				addListener: vi.fn(),
				removeListener: vi.fn(),
				addEventListener: vi.fn(),
				removeEventListener: vi.fn(),
				dispatchEvent: vi.fn(),
			})),
		});
		vi.spyOn(globalThis, "fetch").mockResolvedValue({ ok: true } as Response);
	});

	afterEach(() => {
		cleanup();
		vi.useRealTimers();
		vi.restoreAllMocks();
	});

	async function renderUpdateOffer() {
		const queryClient = new QueryClient({
			defaultOptions: { queries: { retry: false }, mutations: { retry: false } },
		});
		render(
			<QueryClientProvider client={queryClient}>
				<MantineProvider env="test" theme={testMantineTheme}>
					<AppUpdateSection />
				</MantineProvider>
			</QueryClientProvider>,
		);
		await waitFor(() => expect(screen.getByRole("button", { name: /update now/i })).toBeTruthy());
		return queryClient;
	}

	it.each([
		["offline", /couldn't reach the update service/i],
		["failed", /couldn't process the update information/i],
	] as const)("shows %s when the live apply check cannot verify a release", async (checkStatus, message) => {
		applyResult.mockResolvedValue({ applying: false });
		await renderUpdateOffer();
		statusQuery.mockResolvedValue({ ...baseStatus, availableVersion: null, updateAvailable: false, checkStatus });

		fireEvent.click(screen.getByRole("button", { name: /update now/i }));

		expect(await screen.findByText(message)).toBeTruthy();
		expect(screen.queryByText(/you are up to date/i)).toBeNull();
		expect(getAppUpdateStatus).not.toHaveBeenCalled();
	});

	it("keeps polling when the old healthy host reports a cleared update, then reloads for the target version", async () => {
		vi.mocked(getAppUpdateStatus)
			.mockResolvedValueOnce({ data: { ...baseStatus, availableVersion: null, updateAvailable: false } } as never)
			.mockResolvedValueOnce({
				data: { ...baseStatus, currentVersion: "0.1.1", availableVersion: null, updateAvailable: false },
			} as never);
		const queryClient = await renderUpdateOffer();

		vi.useFakeTimers();
		await act(async () => {
			fireEvent.click(screen.getByRole("button", { name: /update now/i }));
			await Promise.resolve();
			await vi.advanceTimersByTimeAsync(2000);
		});

		expect(screen.getByText(/restarting/i)).toBeTruthy();
		const statusKey = [
			{
				_id: "getAppUpdateStatus",
				query: { refresh: null },
			},
		];
		expect(queryClient.getQueryData(statusKey)).toMatchObject({
			availableVersion: "0.1.1",
			updateAvailable: true,
		});
		statusQuery.mockResolvedValue({ ...baseStatus, availableVersion: null, updateAvailable: false });
		await act(async () => {
			await queryClient.refetchQueries({ queryKey: statusKey });
		});
		expect(screen.getByText(/restarting/i)).toBeTruthy();

		await act(async () => {
			await vi.advanceTimersByTimeAsync(2000);
		});

		expect(getAppUpdateStatus).toHaveBeenCalledTimes(2);
	});

	it("reloads for the version the apply actually installed when a newer release replaced the cached offer", async () => {
		// The browser was offered 0.1.1, but the apply's live re-check found and installed 0.1.2.
		applyResult.mockResolvedValue({ applying: true, targetVersion: "0.1.2" });
		vi.mocked(getAppUpdateStatus).mockResolvedValue({
			data: { ...baseStatus, currentVersion: "0.1.2", availableVersion: null, updateAvailable: false },
		} as never);
		await renderUpdateOffer();

		vi.useFakeTimers();
		await act(async () => {
			fireEvent.click(screen.getByRole("button", { name: /update now/i }));
			await Promise.resolve();
			await vi.advanceTimersByTimeAsync(2000);
		});

		// The first probe answered the installed version, so polling stopped there instead of running to the timeout.
		expect(getAppUpdateStatus).toHaveBeenCalledTimes(1);
		await act(async () => {
			await vi.advanceTimersByTimeAsync(10_000);
		});
		expect(getAppUpdateStatus).toHaveBeenCalledTimes(1);
		expect(screen.queryByText(/restarting/i)).toBeNull();
	});
});
