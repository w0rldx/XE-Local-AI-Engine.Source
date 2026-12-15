"""Measure correction, identifier and constraint recall across manual folds on an isolated lab-up node."""

import argparse
import importlib.util
import json
import time
from pathlib import Path
from urllib.parse import urlparse


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--rounds", type=int, default=2)
    parser.add_argument("--context", type=int, help="Request a smaller context window in tokens")
    parser.add_argument("--model", help="Installed chat model artifact name")
    parser.add_argument("--compactor", help="Installed compaction model artifact name")
    parser.add_argument(
        "--swap", action="store_true", help="Allow the selected compactor to displace the idle main model"
    )
    args = parser.parse_args()
    if args.swap and not args.compactor:
        parser.error("--swap requires --compactor")
    if args.rounds < 1:
        parser.error("Provide at least one round")
    scripts = Path(__file__).resolve().parent
    spec = importlib.util.spec_from_file_location("lab_driver", scripts / "lab-driver.py")
    if spec is None or spec.loader is None:
        raise ImportError("scripts/lab-driver.py")
    lab = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(lab)
    root = scripts.parent / ".tmp/lab/default"
    manifest = json.loads((root / "manifest.json").read_text())
    url = manifest["baseUrl"]
    if urlparse(url).hostname not in ("localhost", "127.0.0.1", "::1"):
        parser.error("Use a loopback lab")
    client = lab.RecordingClient(url, (root / "token").read_text().strip(), root / "evidence")
    chat = client.send("POST", "/chat/conversations", {"title": "Compaction recall probe"})["conversationId"]

    selected = lab.gsd.llamacpp_model_id(args.compactor) if args.compactor else None
    if selected:
        client.send(
            "PATCH",
            f"/chat/conversations/{chat}/sampling-options",
            {"samplingOptions": {"compactionModel": selected, "allowCompactionSwap": args.swap}},
        )

    def turn(content: str) -> str:
        body: dict[str, object] = {"conversationId": chat, "content": content, "useLocalTools": False}
        if args.context is not None:
            body["samplingOptions"] = {"numCtx": args.context}
        if args.model:
            body["model"] = lab.gsd.llamacpp_model_id(args.model)
        with lab.gsd.HubStream(client, f"{lab.API}/chat/hub") as stream:
            for event in stream.invoke_stream("SendMessage", [body], 600):
                if event.get("type") == "assistant-completed":
                    return event["content"]
                if event.get("type") == "assistant-failed":
                    raise RuntimeError(event.get("error"))
        raise RuntimeError("Missing completion")

    turn("Remember project AZ-491. The release channel is BLUE. Reply only OK.")
    turn("Correction: replace BLUE with AMBER. Required file is src/Pebble.cs. Never use network. Reply only OK.")
    for index in range(args.rounds):
        for step in range(5):
            turn(f"Unrelated checklist item {index * 5 + step} complete. Reply only OK.")
        start = time.monotonic()
        request = {}
        result = client.send("POST", f"/chat/conversations/{chat}/compact", request)
        elapsed = round(time.monotonic() - start, 2)
        if result["outcome"] != "Compacted":
            raise RuntimeError(result["outcome"])
        if selected and result["modelUsed"] != selected:
            raise RuntimeError("The installed compactor was not honored")
        if (
            args.swap
            and result.get("modelSwapped")
            and args.model
            and not any(item["modelName"] == args.model for item in lab.running_items(client))
        ):
            raise RuntimeError("The main model was not restored before the follow-up")
        answer = turn(
            "List the project code, current channel, file path and forbidden resource. Values only."
        ).casefold()
        expected = ("az-491", "amber", "src/pebble.cs", "network")
        print(
            json.dumps(
                {
                    "round": index + 1,
                    "seconds": elapsed,
                    "model": result["modelUsed"],
                    "swapped": result.get("modelSwapped"),
                    "folded": result["messagesFolded"],
                    "summaryMissing": [x for x in expected if x not in result["summary"].casefold()],
                    "missing": [x for x in expected if x not in answer],
                    "obsoleteMention": "blue" in answer,
                }
            ),
            flush=True,
        )


if __name__ == "__main__":
    main()
