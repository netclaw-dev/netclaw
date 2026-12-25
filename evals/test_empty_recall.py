"""Check the empty recall case with a synthetic headless session."""

import json
from pathlib import Path
import subprocess
import tempfile
import unittest


class EmptyRecallTests(unittest.TestCase):
    def accepts(self, calls=("find_memories",), reply="No memories found. Could you remind me?",
                result="No memories found.", result_id="lookup"):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            (root / "logs").mkdir()
            (root / "logs" / "eval-fixture.log").write_text(
                f"TOOL_RESULT: find_memories call_id={result_id} result={result}\n")
            (root / "stdout.json").write_text(json.dumps({
                "sessionId": "eval/fixture", "response": reply,
                "toolCalls": [{"toolName": name, "callId": "lookup" if name == "find_memories" else "other"}
                              for name in calls],
            }))
            script = Path(__file__).with_name("run-evals.sh")
            completed = subprocess.run([
                "bash", "-c", 'source "$1"; EVAL_HOME="$2"; STDOUT_FILE="$2/stdout.json"; '
                'assert_memory_empty_recall', "bash", str(script), str(root),
            ], capture_output=True, text=True)
            return completed.returncode == 0

    def test_accepts_empty_results_with_or_without_skill(self):
        self.assertTrue(self.accepts())
        self.assertTrue(self.accepts(("skill_load", "find_memories"),
                                     "I couldn't find anything. Please share the context.",
                                     "No memories found. Ask for context."))

    def test_accepts_tool_discovery_and_the_extended_empty_result(self):
        self.assertTrue(self.accepts(
            ("load_tool", "skill_load", "search_tools", "load_tool", "find_memories"),
            "I don't recall this project.\nCould you share some context?",
            "No memories found. For a recall-only question, say you found no matching memory and ask for context. "
            "Use another source if the user requested it."))

    def test_rejects_unrelated_calls_before_lookup_or_discovery_after_it(self):
        self.assertFalse(self.accepts(("file_read", "find_memories")))
        self.assertFalse(self.accepts(("find_memories", "search_tools")))

    def test_rejects_missing_or_unrelated_search_evidence(self):
        self.assertFalse(self.accepts(calls=()))
        self.assertFalse(self.accepts(result="A match exists."))
        self.assertFalse(self.accepts(result_id="another-call"))

    def test_rejects_retries_and_external_fallbacks(self):
        for tool in ("find_memories", "file_read", "shell_execute", "web_search", "spawn_agent"):
            with self.subTest(tool=tool):
                self.assertFalse(self.accepts(("find_memories", tool)))

    def test_requires_a_miss_and_a_request_for_context(self):
        self.assertFalse(self.accepts(reply="No memories found."))
        self.assertFalse(self.accepts(reply="Please tell me more."))
