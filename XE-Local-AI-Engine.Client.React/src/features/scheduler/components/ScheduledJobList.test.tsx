// @vitest-environment jsdom

import { MantineProvider } from "@mantine/core";
import { cleanup, fireEvent, render, screen } from "@testing-library/react";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";

import responsiveTableClasses from "@/core/ui/components/ResponsiveTable/ResponsiveTable.module.css";
import { ScheduledJobList } from "@/features/scheduler/components/ScheduledJobList";
import type { ScheduledJob } from "@/features/scheduler/models/SchedulerModels";
import { installJsdomEnvironmentMocks, testMantineTheme } from "@/test/MantineTestRender";

vi.mock("react-i18next", () => ({
	useTranslation: () => ({
		t: (_key: string, defaultValue?: string, options?: Record<string, unknown>) => {
			let text = defaultValue ?? _key;
			if (options) {
				for (const [name, value] of Object.entries(options)) {
					text = text.replace(`{{${name}}}`, String(value));
				}
			}
			return text;
		},
	}),
}));

const cronJob: ScheduledJob = {
	id: "job-1",
	templateId: "cleanup",
	displayName: "Nightly cleanup",
	description: "Removes old rows",
	enabled: false,
	scheduleKind: "Cron",
	cronExpression: "0 0 3 * * ?",
	intervalSeconds: null,
	repeatCount: null,
	startAtUtc: null,
	endAtUtc: null,
	timeZoneId: "UTC",
	misfirePolicy: "Smart",
	preventOverlap: true,
	maxRuntimeSeconds: null,
	hasParameters: true,
	createdBy: "User",
	createdAtUtc: 1000,
	updatedAtUtc: 2000,
	disabledAtUtc: null,
	deletedAtUtc: null,
};

function renderList(props: Partial<Parameters<typeof ScheduledJobList>[0]> = {}) {
	const handlers = {
		onEdit: vi.fn(),
		onDelete: vi.fn(),
		onTrigger: vi.fn(),
		onToggleEnabled: vi.fn(),
	};
	render(
		<MantineProvider env="test" theme={testMantineTheme}>
			<ScheduledJobList jobs={[cronJob]} isMutating={false} {...handlers} {...props} />
		</MantineProvider>,
	);
	return handlers;
}

describe("ScheduledJobList", () => {
	beforeEach(() => {
		installJsdomEnvironmentMocks();
	});

	afterEach(() => {
		cleanup();
		vi.clearAllMocks();
	});

	it("renders the jobs table with the cron schedule summary", () => {
		renderList();

		expect(screen.getByTestId("scheduler-jobs-table")).toBeTruthy();
		expect(screen.getByText("0 0 3 * * ?")).toBeTruthy();
	});

	// A one-line clamp cut a cron expression to "0 0 3 1 1…", which cannot be read at all: the cell wraps instead.
	it("wraps the schedule instead of ellipsizing it", () => {
		renderList();

		const schedule = screen.getByTestId("scheduler-job-schedule-job-1");
		expect(schedule.hasAttribute("data-line-clamp")).toBe(false);
		expect(schedule.closest("td")?.classList.contains(responsiveTableClasses["wrap"] ?? "missing")).toBe(true);
	});

	it("shows a has-parameters badge instead of the raw parameter value", () => {
		renderList();

		expect(screen.getByTestId("scheduler-job-has-parameters-job-1")).toBeTruthy();
	});

	it("floors the kind badge at its full label width so a squeezed column cannot clip it", () => {
		renderList();

		expect(screen.getByTestId("scheduler-job-kind-job-1").style.minWidth).toBe("max-content");
	});

	it("shows the empty state when there are no jobs", () => {
		renderList({ jobs: [] });

		expect(screen.getByTestId("scheduler-jobs-empty")).toBeTruthy();
	});

	it("toggles a job enabled through the row switch", () => {
		const handlers = renderList();

		fireEvent.click(screen.getByTestId("scheduler-job-enabled-job-1"));

		expect(handlers.onToggleEnabled).toHaveBeenCalledWith(cronJob, true);
	});

	it("triggers an enabled job through the row action", () => {
		const enabled = { ...cronJob, enabled: true };
		const handlers = renderList({ jobs: [enabled] });

		fireEvent.click(screen.getByTestId("scheduler-job-trigger-job-1"));

		expect(handlers.onTrigger).toHaveBeenCalledWith(enabled);
	});

	it.each([
		{ enabled: false, isMutating: false },
		{ enabled: true, isMutating: true },
	])("disables Run now with enabled=$enabled and isMutating=$isMutating", ({ enabled, isMutating }) => {
		const handlers = renderList({ jobs: [{ ...cronJob, enabled }], isMutating });
		const trigger = screen.getByTestId<HTMLButtonElement>("scheduler-job-trigger-job-1");

		expect(trigger.disabled).toBe(true);
		fireEvent.click(trigger);
		expect(handlers.onTrigger).not.toHaveBeenCalled();
	});

	it("edits a job through the row action", () => {
		const handlers = renderList();

		fireEvent.click(screen.getByTestId("scheduler-job-edit-job-1"));

		expect(handlers.onEdit).toHaveBeenCalledWith("job-1");
	});

	it("keeps the row actions on one line so delete never wraps under the others", () => {
		renderList();

		const group = screen.getByTestId("scheduler-job-delete-job-1").parentElement as HTMLElement;
		expect(group.style.getPropertyValue("--group-wrap")).toBe("nowrap");
	});

	it("renders a card per job on a phone with the switch and every action in reach", () => {
		const originalWidth = window.innerWidth;
		Object.defineProperty(window, "innerWidth", { configurable: true, writable: true, value: 390 });
		try {
			const handlers = renderList();

			expect(screen.getByTestId("scheduler-job-row-job-1").tagName).toBe("LI");
			fireEvent.click(screen.getByTestId("scheduler-job-delete-job-1"));
			expect(handlers.onDelete).toHaveBeenCalledWith(cronJob);
			expect(screen.getByTestId("scheduler-job-enabled-job-1")).toBeTruthy();
		} finally {
			Object.defineProperty(window, "innerWidth", { configurable: true, writable: true, value: originalWidth });
		}
	});
});
