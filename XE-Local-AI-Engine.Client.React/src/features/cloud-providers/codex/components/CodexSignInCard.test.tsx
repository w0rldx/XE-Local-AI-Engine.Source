// @vitest-environment jsdom

import { MantineProvider } from "@mantine/core";
import { QueryClient, QueryClientProvider } from "@tanstack/react-query";
import { cleanup, fireEvent, render, screen } from "@testing-library/react";
import type { ReactElement } from "react";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";

// Mock the codex query hooks so tests never hit the network.
const { mockHooks } = vi.hoisted(() => ({
	mockHooks: {
		statusFn: vi.fn(),
		loginFn: vi.fn(),
		logoutFn: vi.fn(),
		loginReset: vi.fn(),
	},
}));

vi.mock("@/features/cloud-providers/codex/queries/useCodexAuth", () => ({
	useCodexStatus: () => ({
		data: mockHooks.statusFn(),
		isError: false,
		error: null,
	}),
	useCodexLogin: (onAuthorizeUrl: (url: string) => void) => ({
		mutate: (args: unknown) => {
			const url: unknown = mockHooks.loginFn(args);
			if (typeof url === "string") {
				onAuthorizeUrl(url);
			}
		},
		isPending: false,
		isError: false,
		error: null,
		reset: mockHooks.loginReset,
	}),
	useCodexLogout: (onSuccess: () => void) => ({
		mutate: () => {
			mockHooks.logoutFn();
			onSuccess?.();
		},
		isPending: false,
	}),
}));

import { CodexSignInCard } from "@/features/cloud-providers/codex/components/CodexSignInCard";
import { installJsdomEnvironmentMocks, testMantineTheme } from "@/test/MantineTestRender";

function renderCard(): void {
	const queryClient = new QueryClient({
		defaultOptions: { queries: { retry: false }, mutations: { retry: false } },
	});
	const ui: ReactElement = (
		<QueryClientProvider client={queryClient}>
			<MantineProvider env="test" theme={testMantineTheme}>
				<CodexSignInCard />
			</MantineProvider>
		</QueryClientProvider>
	);
	render(ui);
}

describe("CodexSignInCard", () => {
	beforeEach(() => {
		installJsdomEnvironmentMocks();
		// Default: signed out, no pending status.
		mockHooks.statusFn.mockReturnValue({ signedIn: false, loginPending: false });
		mockHooks.loginFn.mockReturnValue(undefined);
	});

	afterEach(() => {
		cleanup();
		vi.clearAllMocks();
	});

	it("renders sign-in button in signed-out state", () => {
		renderCard();
		expect(screen.getByRole("button", { name: "Sign in with ChatGPT" })).toBeTruthy();
	});

	it("does not show signed-in badge when signed out", () => {
		renderCard();
		expect(screen.getByText("Not signed in")).toBeTruthy();
		expect(screen.queryByText("Account:")).toBeNull();
		expect(screen.queryByRole("button", { name: "Sign out" })).toBeNull();
	});

	it("shows account id and sign-out button when signed in", () => {
		mockHooks.statusFn.mockReturnValue({
			signedIn: true,
			accountId: "user-abc-123",
			expiresAtUtc: null,
		});
		renderCard();
		expect(screen.getByText("Signed in")).toBeTruthy();
		expect(screen.getByText("user-abc-123")).toBeTruthy();
		expect(screen.getByRole("button", { name: "Sign out" })).toBeTruthy();
	});

	it("calls logout mutate when sign-out button clicked", () => {
		mockHooks.statusFn.mockReturnValue({
			signedIn: true,
			accountId: "user-abc-123",
			expiresAtUtc: null,
		});
		renderCard();
		fireEvent.click(screen.getByRole("button", { name: "Sign out" }));
		expect(mockHooks.logoutFn).toHaveBeenCalledTimes(1);
	});

	it("keeps sign-out available during reauthentication and clears the pending login on sign-out", () => {
		mockHooks.statusFn.mockReturnValue({ signedIn: false, expiresAtUtc: "2025-01-03T10:00:00Z" });
		mockHooks.loginFn.mockReturnValue("https://example.test/authorize");
		renderCard();

		expect(screen.getByText("Access expired")).toBeTruthy();
		expect(screen.getByText("Unknown")).toBeTruthy();
		fireEvent.click(screen.getByRole("button", { name: "Sign in with ChatGPT" }));
		expect(screen.getByDisplayValue("https://example.test/authorize")).toBeTruthy();
		expect(screen.queryByRole("button", { name: "Sign in with ChatGPT" })).toBeNull();

		mockHooks.statusFn.mockReturnValue({ signedIn: false, loginPending: false });
		fireEvent.click(screen.getByRole("button", { name: "Sign out" }));
		expect(mockHooks.logoutFn).toHaveBeenCalledTimes(1);
		expect(screen.queryByDisplayValue("https://example.test/authorize")).toBeNull();
		expect(screen.getByRole("button", { name: "Sign in with ChatGPT" })).toBeTruthy();
	});

	it("always renders the egress notice", () => {
		renderCard();
		expect(screen.getByText(/Messages sent with this provider leave your device to OpenAI/)).toBeTruthy();
	});

	it("does not show sign-in button when signed in", () => {
		mockHooks.statusFn.mockReturnValue({
			signedIn: true,
			accountId: "user-abc-123",
			expiresAtUtc: null,
		});
		renderCard();
		expect(screen.queryByRole("button", { name: "Sign in with ChatGPT" })).toBeNull();
	});
});
