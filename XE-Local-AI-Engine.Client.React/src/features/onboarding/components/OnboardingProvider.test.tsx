// @vitest-environment jsdom

import { MantineProvider } from "@mantine/core";
import { act, cleanup, fireEvent, render, screen, waitFor } from "@testing-library/react";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";

const {
	joyrideProps,
	onEventRef,
	stateRef,
	markDoneMock,
	modelsRef,
	conversationsRef,
	toastErrorMock,
	acknowledgementRef,
	pathnameRef,
	choicesIdleRef,
} = vi.hoisted(() => ({
	choicesIdleRef: { current: undefined as boolean | undefined },
	pathnameRef: { current: "/chat" },
	joyrideProps: { current: null as null | { run: boolean; stepIndex: number; steps: { title?: string }[] } },
	onEventRef: { current: null as null | ((data: Record<string, unknown>) => void) },
	stateRef: {
		current: { isResolved: true, isSuccess: true, statusByKey: {} as Record<string, "completed" | "skipped" | undefined> },
	},
	markDoneMock: vi.fn(),
	modelsRef: {
		current: { data: undefined, isSuccess: false } as {
			data?: {
				items?: { modelName: string; kind?: string; provider?: string }[];
				selectedModelName?: string | null;
			};
			isSuccess: boolean;
		},
	},
	conversationsRef: {
		current: [] as [readonly unknown[], { messages?: { role: string; content: string }[] }][],
	},
	toastErrorMock: vi.fn(),
	acknowledgementRef: {
		current: { data: { acknowledged: true }, isPending: false } as { data?: { acknowledged: boolean }; isPending: boolean },
	},
}));

vi.mock("react-joyride", async (importOriginal) => {
	const actual = await importOriginal<typeof import("react-joyride")>();
	return {
		...actual,
		Joyride: (props: {
			run: boolean;
			stepIndex: number;
			steps: { title?: string }[];
			onEvent?: (data: Record<string, unknown>) => void;
		}) => {
			joyrideProps.current = { run: props.run, stepIndex: props.stepIndex, steps: props.steps };
			onEventRef.current = props.onEvent ?? null;
			return null;
		},
	};
});

vi.mock("@/core/onboarding/hooks/useTourState", async (importOriginal) => ({
	...(await importOriginal<typeof import("@/core/onboarding/hooks/useTourState")>()),
	useTutorialState: () => ({ ...stateRef.current, markDone: markDoneMock }),
}));

vi.mock("@tanstack/react-query", () => ({
	useQuery: (options: { queryKey?: readonly unknown[] }) =>
		options.queryKey?.[0] === "ai-acknowledgement" ? acknowledgementRef.current : modelsRef.current,
	useQueryClient: () => ({
		getQueriesData: () => conversationsRef.current,
		getQueryCache: () => ({ subscribe: () => () => undefined }),
	}),
	notifyManager: { batchCalls: <T,>(callback: T) => callback },
}));
vi.mock("@/core/api/generated/@tanstack/react-query.gen", () => ({
	listLocalModelsOptions: () => ({}),
	getAiAcknowledgementOptions: () => ({ queryKey: ["ai-acknowledgement"] }),
}));
vi.mock("@/core/ui/notifications/Toast", () => ({ toast: { error: toastErrorMock } }));
// The card is tested on its own; here only the provider's "no other overlay is open" signal matters.
vi.mock("@/features/onboarding/components/FirstRunChoicesCard", () => ({
	FirstRunChoicesCard: ({ idle }: { idle: boolean }) => {
		choicesIdleRef.current = idle;
		return null;
	},
}));
vi.mock("@tanstack/react-router", async (importOriginal) => ({
	...(await importOriginal<typeof import("@tanstack/react-router")>()),
	useRouterState: ({ select }: { select: (state: { location: { pathname: string } }) => unknown }) =>
		select({ location: { pathname: pathnameRef.current } }),
}));
vi.mock("@/core/integrations/tanstack-router/Router", () => ({
	router: { state: { location: { pathname: "/" } }, navigate: vi.fn().mockResolvedValue(undefined) },
}));
vi.mock("react-i18next", () => ({
	useTranslation: () => ({
		t: (key: string) => key,
		i18n: { changeLanguage: vi.fn().mockResolvedValue(undefined) },
	}),
}));

import { ACTIONS, EVENTS, STATUS } from "react-joyride";

import { OnboardingProvider } from "@/features/onboarding/components/OnboardingProvider";
import { type OnboardingContextValue, useOnboarding } from "@/core/onboarding/context/OnboardingContext";
import { tutorialProgressStorageKey } from "@/core/onboarding/hooks/useTourState";
import { testMantineTheme } from "@/test/MantineTestRender";

const contextRef = { current: null as OnboardingContextValue | null };

function ContextCapture() {
	contextRef.current = useOnboarding();
	return null;
}

function installDomMocks() {
	Object.defineProperty(window, "matchMedia", {
		writable: true,
		value: vi.fn(() => ({ matches: false, addEventListener: vi.fn(), removeEventListener: vi.fn() })),
	});
	Object.defineProperty(window, "ResizeObserver", {
		writable: true,
		value: class ResizeObserverMock {
			observe = vi.fn();

			unobserve = vi.fn();

			disconnect = vi.fn();
		},
	});
}

function renderProvider() {
	return render(
		<MantineProvider env="test" theme={testMantineTheme}>
			<OnboardingProvider>
				<ContextCapture />
				app
			</OnboardingProvider>
		</MantineProvider>,
	);
}

// Joyride is a lazy chunk, so a started tour renders it a tick after the click.
async function waitForTour() {
	await waitFor(() => expect(joyrideProps.current?.run).toBe(true));
}

function applyModelsQuery(view: ReturnType<typeof renderProvider>, query: typeof modelsRef.current) {
	modelsRef.current = query;
	act(() => {
		view.rerender(
			<MantineProvider env="test" theme={testMantineTheme}>
				<OnboardingProvider>
					<ContextCapture />
					app
				</OnboardingProvider>
			</MantineProvider>,
		);
	});
}

function applyConversations(view: ReturnType<typeof renderProvider>, conversations: typeof conversationsRef.current) {
	conversationsRef.current = conversations;
	act(() => {
		view.rerender(
			<MantineProvider env="test" theme={testMantineTheme}>
				<OnboardingProvider>
					<ContextCapture />
					app
				</OnboardingProvider>
			</MantineProvider>,
		);
	});
}

beforeEach(() => {
	installDomMocks();
	localStorage.clear();
	joyrideProps.current = null;
	contextRef.current = null;
	stateRef.current = { isResolved: true, isSuccess: true, statusByKey: {} };
	modelsRef.current = { data: undefined, isSuccess: false };
	acknowledgementRef.current = { data: { acknowledged: true }, isPending: false };
	pathnameRef.current = "/chat";
	conversationsRef.current = [];
	markDoneMock.mockImplementation((_key: string, _status: string, callbacks?: { onSuccess?: () => void }) =>
		callbacks?.onSuccess?.(),
	);
});

afterEach(() => {
	cleanup();
	vi.clearAllMocks();
});

// The AI acknowledgement opens on the same first visit; two dialogs at once would leave the welcome's buttons covered.
describe("AI acknowledgement first", () => {
	it("holds the welcome dialog until the acknowledgement is accepted", () => {
		acknowledgementRef.current = { data: { acknowledged: false }, isPending: false };
		const view = renderProvider();
		expect(screen.queryByTestId("onboarding-welcome-start")).toBeNull();

		acknowledgementRef.current = { data: { acknowledged: true }, isPending: false };
		applyConversations(view, []);
		expect(screen.getByTestId("onboarding-welcome-start")).toBeTruthy();
	});

	it("does not hold the welcome dialog back when the acknowledgement read failed", () => {
		acknowledgementRef.current = { data: undefined, isPending: false };
		renderProvider();
		expect(screen.getByTestId("onboarding-welcome-start")).toBeTruthy();
	});

	// The layout mounts the acknowledgement on every page, so a first visit that starts on a deep link waits for it too.
	it("holds the welcome dialog for the acknowledgement on a route other than chat", () => {
		acknowledgementRef.current = { data: { acknowledged: false }, isPending: false };
		pathnameRef.current = "/models";
		renderProvider();
		expect(screen.queryByTestId("onboarding-welcome-start")).toBeNull();
	});
});

// The one-time first-run choices card must never be a third overlay over the acknowledgement, the welcome dialog or a tour.
describe("first-run choices card", () => {
	it("waits for the acknowledgement and the welcome dialog", () => {
		acknowledgementRef.current = { data: { acknowledged: false }, isPending: false };
		const view = renderProvider();
		expect(choicesIdleRef.current).toBe(false);

		acknowledgementRef.current = { data: { acknowledged: true }, isPending: false };
		applyConversations(view, []);
		expect(screen.getByTestId("onboarding-welcome-start")).toBeTruthy();
		expect(choicesIdleRef.current).toBe(false);

		fireEvent.click(screen.getByTestId("onboarding-welcome-skip"));
		expect(choicesIdleRef.current).toBe(true);
	});

	it("waits while a tour runs", async () => {
		renderProvider();
		fireEvent.click(screen.getByTestId("onboarding-welcome-start"));
		await waitForTour();
		expect(joyrideProps.current?.run).toBe(true);
		expect(choicesIdleRef.current).toBe(false);
	});
});

describe("explicit opt-in", () => {
	it("never auto-starts when progress exists and changes the invitation CTA to Resume", () => {
		localStorage.setItem(tutorialProgressStorageKey("main-app-v1"), JSON.stringify({ format: 1, stepId: "chatInput" }));
		renderProvider();
		// Not even loaded: Joyride is a lazy chunk fetched by the first tour start.
		expect(joyrideProps.current).toBeNull();
		expect(screen.getByTestId("onboarding-welcome-start").textContent).toBe("onboarding.actions.resume");
	});

	it("starts only after the explicit Start click", async () => {
		renderProvider();
		// The shell does not load react-joyride until a tour is asked for.
		expect(joyrideProps.current).toBeNull();
		fireEvent.click(screen.getByTestId("onboarding-welcome-start"));
		await waitForTour();
		expect(joyrideProps.current?.run).toBe(true);
	});
});

describe("frozen Quick Start readiness", () => {
	it.each([
		["ready", { data: { items: [{ modelName: "chat", kind: "Chat" }], selectedModelName: "chat" }, isSuccess: true }, "navChat"],
		["installed-unselected", { data: { items: [{ modelName: "chat", kind: "Chat" }] }, isSuccess: true }, "setDefaultModel"],
		["missing", { data: { items: [], selectedModelName: null }, isSuccess: true }, "navModels"],
		[
			"cloud-only",
			{
				data: {
					items: [{ modelName: "gpt-5.3-codex", kind: "Chat", provider: "CodexOAuth" }],
					selectedModelName: "gpt-5.3-codex",
				},
				isSuccess: true,
			},
			"navModels",
		],
		["unresolved", { data: undefined, isSuccess: false }, "navModels"],
		[
			"a failed refresh keeping an older ready list",
			{ data: { items: [{ modelName: "chat", kind: "Chat" }], selectedModelName: "chat" }, isSuccess: false },
			"navModels",
		],
	])("selects the canonical first step for %s", async (_name, query, firstStepId) => {
		modelsRef.current = query;
		const view = renderProvider();
		fireEvent.click(screen.getByTestId("onboarding-welcome-start"));
		await waitForTour();
		expect(joyrideProps.current?.steps[0]?.title).toContain(`.${firstStepId}.title`);
		const frozenLength = joyrideProps.current?.steps.length;
		applyModelsQuery(view, {
			data: { items: [{ modelName: "chat", kind: "Chat" }], selectedModelName: "chat" },
			isSuccess: true,
		});
		expect(joyrideProps.current?.steps.length).toBe(frozenLength);
	});

	it("finishes the frozen flow as completed and clears progress", async () => {
		modelsRef.current = {
			data: { items: [{ modelName: "chat", kind: "Chat" }], selectedModelName: "chat" },
			isSuccess: true,
		};
		renderProvider();
		fireEvent.click(screen.getByTestId("onboarding-welcome-start"));
		await waitForTour();
		act(() => onEventRef.current?.({ type: EVENTS.STEP_AFTER, action: ACTIONS.NEXT, index: 3, status: STATUS.RUNNING }));
		expect(markDoneMock).toHaveBeenCalledWith(
			"main-app-v1",
			"completed",
			expect.objectContaining({ onSuccess: expect.any(Function), onError: expect.any(Function) }),
		);
		expect(localStorage.getItem(tutorialProgressStorageKey("main-app-v1"))).toBeNull();
	});

	it("advances within the frozen plan when model installation and default selection complete", async () => {
		modelsRef.current = { data: { items: [], selectedModelName: null }, isSuccess: true };
		const view = renderProvider();
		fireEvent.click(screen.getByTestId("onboarding-welcome-start"));
		await waitForTour();
		act(() => onEventRef.current?.({ type: EVENTS.STEP_AFTER, action: ACTIONS.NEXT, index: 0, status: STATUS.RUNNING }));
		expect(joyrideProps.current?.stepIndex).toBe(1);

		applyModelsQuery(view, { data: { items: [{ modelName: "chat", kind: "Chat" }] }, isSuccess: true });
		expect(joyrideProps.current?.stepIndex).toBe(2);

		applyModelsQuery(view, {
			data: { items: [{ modelName: "chat", kind: "Chat" }], selectedModelName: "chat" },
			isSuccess: true,
		});
		expect(joyrideProps.current?.stepIndex).toBe(3);
	});

	it("skips the already-satisfied default step when install and selection resolve together", async () => {
		modelsRef.current = { data: { items: [], selectedModelName: null }, isSuccess: true };
		const view = renderProvider();
		fireEvent.click(screen.getByTestId("onboarding-welcome-start"));
		await waitForTour();
		act(() => onEventRef.current?.({ type: EVENTS.STEP_AFTER, action: ACTIONS.NEXT, index: 0, status: STATUS.RUNNING }));

		applyModelsQuery(view, {
			data: { items: [{ modelName: "chat", kind: "Chat" }], selectedModelName: "chat" },
			isSuccess: true,
		});

		expect(joyrideProps.current?.stepIndex).toBe(3);
	});

	it.each([
		[
			"the install and default steps",
			{ data: { items: [{ modelName: "chat", kind: "Chat" }], selectedModelName: "chat" }, isSuccess: true },
			3,
		],
		["only the install step", { data: { items: [{ modelName: "chat", kind: "Chat" }] }, isSuccess: true }, 2],
	])("skips %s when readiness changes before entering the setup step", async (_name, query, expectedIndex) => {
		modelsRef.current = { data: { items: [], selectedModelName: null }, isSuccess: true };
		const view = renderProvider();
		fireEvent.click(screen.getByTestId("onboarding-welcome-start"));
		await waitForTour();

		applyModelsQuery(view, query);
		expect(joyrideProps.current?.stepIndex).toBe(0);
		act(() => onEventRef.current?.({ type: EVENTS.STEP_AFTER, action: ACTIONS.NEXT, index: 0, status: STATUS.RUNNING }));

		expect(joyrideProps.current?.stepIndex).toBe(expectedIndex);
	});

	it("completes when a slow assistant reply arrives after entering the final step", async () => {
		modelsRef.current = {
			data: { items: [{ modelName: "chat", kind: "Chat" }], selectedModelName: "chat" },
			isSuccess: true,
		};
		conversationsRef.current = [[["conversations", "existing"], { messages: [{ role: "assistant", content: "Earlier" }] }]];
		const view = renderProvider();
		fireEvent.click(screen.getByTestId("onboarding-welcome-start"));
		await waitForTour();
		for (let index = 0; index < 3; index += 1) {
			act(() => onEventRef.current?.({ type: EVENTS.STEP_AFTER, action: ACTIONS.NEXT, index, status: STATUS.RUNNING }));
		}
		expect(joyrideProps.current?.stepIndex).toBe(3);
		expect(markDoneMock).not.toHaveBeenCalled();

		applyConversations(view, [
			[["conversations", "existing"], { messages: [{ role: "assistant", content: "Earlier" }] }],
			[["conversations", "new"], { messages: [{ role: "assistant", content: "Hello!" }] }],
		]);

		expect(markDoneMock).toHaveBeenCalledWith(
			"main-app-v1",
			"completed",
			expect.objectContaining({ onSuccess: expect.any(Function), onError: expect.any(Function) }),
		);
		expect(joyrideProps.current?.run).toBe(false);
	});

	it("completes when a fast assistant reply arrives before entering the final step", async () => {
		modelsRef.current = {
			data: { items: [{ modelName: "chat", kind: "Chat" }], selectedModelName: "chat" },
			isSuccess: true,
		};
		conversationsRef.current = [[["conversations", "existing"], { messages: [{ role: "assistant", content: "Earlier" }] }]];
		const view = renderProvider();
		fireEvent.click(screen.getByTestId("onboarding-welcome-start"));
		await waitForTour();
		for (let index = 0; index < 2; index += 1) {
			act(() => onEventRef.current?.({ type: EVENTS.STEP_AFTER, action: ACTIONS.NEXT, index, status: STATUS.RUNNING }));
		}
		expect(joyrideProps.current?.stepIndex).toBe(2);

		applyConversations(view, [
			[["conversations", "existing"], { messages: [{ role: "assistant", content: "Earlier" }] }],
			[["conversations", "new"], { messages: [{ role: "assistant", content: "Hello!" }] }],
		]);
		expect(markDoneMock).not.toHaveBeenCalled();

		act(() => onEventRef.current?.({ type: EVENTS.STEP_AFTER, action: ACTIONS.NEXT, index: 2, status: STATUS.RUNNING }));

		expect(markDoneMock).toHaveBeenCalledWith(
			"main-app-v1",
			"completed",
			expect.objectContaining({ onSuccess: expect.any(Function), onError: expect.any(Function) }),
		);
		expect(joyrideProps.current?.run).toBe(false);
	});

	it("does not downgrade a same-session completion when its replay is closed", async () => {
		modelsRef.current = {
			data: { items: [{ modelName: "chat", kind: "Chat" }], selectedModelName: "chat" },
			isSuccess: true,
		};
		renderProvider();
		fireEvent.click(screen.getByTestId("onboarding-welcome-start"));
		await waitForTour();
		act(() => onEventRef.current?.({ type: EVENTS.STEP_AFTER, action: ACTIONS.NEXT, index: 3, status: STATUS.RUNNING }));
		expect(markDoneMock).toHaveBeenCalledTimes(1);
		expect(markDoneMock).toHaveBeenLastCalledWith(
			"main-app-v1",
			"completed",
			expect.objectContaining({ onSuccess: expect.any(Function), onError: expect.any(Function) }),
		);

		act(() => contextRef.current?.restart("quick-start"));
		expect(joyrideProps.current?.run).toBe(true);
		act(() => onEventRef.current?.({ type: EVENTS.STEP_AFTER, action: ACTIONS.CLOSE, index: 0, status: STATUS.RUNNING }));

		expect(markDoneMock).toHaveBeenCalledTimes(1);
		expect(contextRef.current?.tutorials["quick-start"].status).toBe("completed");
	});

	it("keeps completed when consecutive completion and skip saves resolve out of order", async () => {
		const callbacks: Array<{
			status: string;
			onSuccess?: () => void;
		}> = [];
		markDoneMock.mockImplementation((_key: string, status: string, resultCallbacks?: { onSuccess?: () => void }) => {
			callbacks.push({ status, onSuccess: resultCallbacks?.onSuccess });
		});
		modelsRef.current = {
			data: { items: [{ modelName: "chat", kind: "Chat" }], selectedModelName: "chat" },
			isSuccess: true,
		};
		renderProvider();
		fireEvent.click(screen.getByTestId("onboarding-welcome-start"));
		await waitForTour();
		act(() => onEventRef.current?.({ type: EVENTS.STEP_AFTER, action: ACTIONS.NEXT, index: 3, status: STATUS.RUNNING }));
		act(() => contextRef.current?.restart("quick-start"));
		act(() => onEventRef.current?.({ type: EVENTS.STEP_AFTER, action: ACTIONS.CLOSE, index: 0, status: STATUS.RUNNING }));

		expect(callbacks.map((entry) => entry.status)).toEqual(["completed", "skipped"]);
		act(() => callbacks[1]?.onSuccess?.());
		expect(contextRef.current?.tutorials["quick-start"].status).toBe("skipped");
		act(() => callbacks[0]?.onSuccess?.());
		expect(contextRef.current?.tutorials["quick-start"].status).toBe("completed");
	});

	it("lets a persisted completion override an earlier local skip", () => {
		const view = renderProvider();
		act(() => contextRef.current?.dismiss("agents-basics"));
		expect(contextRef.current?.tutorials["agents-basics"].status).toBe("skipped");

		stateRef.current = {
			isResolved: true,
			isSuccess: true,
			statusByKey: { "agents-v1": "completed" },
		};
		act(() => {
			view.rerender(
				<MantineProvider env="test" theme={testMantineTheme}>
					<OnboardingProvider>
						<ContextCapture />
						app
					</OnboardingProvider>
				</MantineProvider>,
			);
		});

		expect(contextRef.current?.tutorials["agents-basics"].status).toBe("completed");
	});

	it("does not replace an already active tutorial", async () => {
		modelsRef.current = { data: { items: [], selectedModelName: null }, isSuccess: true };
		renderProvider();
		fireEvent.click(screen.getByTestId("onboarding-welcome-start"));
		await waitForTour();
		expect(contextRef.current?.activeTutorialId).toBe("quick-start");

		act(() => contextRef.current?.start("agents-basics"));

		expect(contextRef.current?.activeTutorialId).toBe("quick-start");
		expect(joyrideProps.current?.steps[0]?.title).toContain(".navModels.title");
	});

	it("reports a failed terminal-state save without presenting it as persisted", () => {
		markDoneMock.mockImplementation((_key: string, _status: string, callbacks?: { onError?: () => void }) =>
			callbacks?.onError?.(),
		);
		renderProvider();

		act(() => contextRef.current?.dismiss("agents-basics"));

		expect(contextRef.current?.tutorials["agents-basics"].status).toBeUndefined();
		expect(toastErrorMock).toHaveBeenCalledWith("onboarding.errors.saveState");
	});
});

describe("controlled tutorial recovery", () => {
	beforeEach(() => {
		modelsRef.current = { data: { items: [], selectedModelName: null }, isSuccess: true };
	});

	it("keeps Back available on an action step", async () => {
		renderProvider();
		fireEvent.click(screen.getByTestId("onboarding-welcome-start"));
		await waitForTour();
		act(() => onEventRef.current?.({ type: EVENTS.STEP_AFTER, action: ACTIONS.NEXT, index: 0, status: STATUS.RUNNING }));
		expect(joyrideProps.current?.stepIndex).toBe(1);

		act(() => onEventRef.current?.({ type: EVENTS.STEP_AFTER, action: ACTIONS.PREV, index: 1, status: STATUS.RUNNING }));

		expect(joyrideProps.current?.stepIndex).toBe(0);
	});

	it("advances after bounded missing-target retries instead of dead-ending", async () => {
		renderProvider();
		fireEvent.click(screen.getByTestId("onboarding-welcome-start"));
		await waitForTour();
		act(() => onEventRef.current?.({ type: EVENTS.STEP_AFTER, action: ACTIONS.NEXT, index: 0, status: STATUS.RUNNING }));

		for (let attempt = 0; attempt <= 4; attempt += 1) {
			act(() =>
				onEventRef.current?.({ type: EVENTS.TARGET_NOT_FOUND, action: ACTIONS.UPDATE, index: 1, status: STATUS.RUNNING }),
			);
		}

		expect(joyrideProps.current?.run).toBe(true);
		expect(joyrideProps.current?.stepIndex).toBe(2);
		expect(markDoneMock).not.toHaveBeenCalled();
	});

	it("records skipped and stops when an incomplete tutorial is closed", async () => {
		renderProvider();
		fireEvent.click(screen.getByTestId("onboarding-welcome-start"));
		await waitForTour();

		act(() => onEventRef.current?.({ type: EVENTS.STEP_AFTER, action: ACTIONS.CLOSE, index: 0, status: STATUS.RUNNING }));

		expect(markDoneMock).toHaveBeenCalledWith(
			"main-app-v1",
			"skipped",
			expect.objectContaining({ onSuccess: expect.any(Function), onError: expect.any(Function) }),
		);
		expect(joyrideProps.current?.run).toBe(false);
		expect(localStorage.getItem(tutorialProgressStorageKey("main-app-v1"))).toBeNull();
	});
});
