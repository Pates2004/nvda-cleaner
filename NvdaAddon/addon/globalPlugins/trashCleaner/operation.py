import json
from pathlib import Path
import subprocess
from threading import Event, Lock, Thread
from typing import Callable

from .schedule import CustomFolder, ExcludedPath, Reporting, Selection, is_location_id


def request_engine(executable: Path, argument: str, data=None, timeout=5):
    try:
        result = subprocess.run(
            [str(executable), argument], input=json.dumps(data) + "\n" if data is not None else "",
            capture_output=True, text=True, encoding="utf-8", creationflags=subprocess.CREATE_NO_WINDOW,
            timeout=timeout,
        )
    except subprocess.TimeoutExpired as error:
        raise ValueError("Upłynął czas oczekiwania na silnik czyszczenia.") from error
    if result.returncode:
        raise ValueError(result.stderr.strip() or "Silnik czyszczenia zgłosił błąd.")
    return json.loads(result.stdout)


def validate_folder(executable: Path, folder: CustomFolder) -> str:
    return request_engine(executable, "--validate-folder", folder.to_json())["Path"]


def read_catalog(executable: Path):
    rows = request_engine(executable, "--catalog")
    if not isinstance(rows, list) or not all(isinstance(row, dict) and is_location_id(row.get("Id"))
                                               and isinstance(row.get("Label"), str)
                                               and isinstance(row.get("Categories"), list) for row in rows):
        raise ValueError("Nie udało się odczytać fabrycznej listy.")
    return [(row["Id"], row["Label"], tuple(row["Categories"])) for row in rows]


class Operation:
    def __init__(
        self,
        mode: str,
        executable: Path,
        selection: Selection,
        preview: Callable,
        completion: Callable,
        finished: Callable,
        custom: tuple[CustomFolder, ...] = (),
        exclusions: tuple[ExcludedPath, ...] = (),
        hidden: tuple[str, ...] = (),
        reporting: Reporting = Reporting(),
    ):
        self.mode = mode
        self._executable = executable
        self._selection = selection
        self._preview = preview
        self._completion = completion
        self._finished = finished
        self._custom = tuple(folder for folder in custom if folder.id in selection.targets)
        self._exclusions = tuple(item.path for item in exclusions)
        self._hidden = hidden
        self.reporting = reporting
        self.presented_result = False
        self._lock = Lock()
        self._process = None
        self._decision = Event()
        self._accepted = False
        self._cancelled = False

    def start(self) -> None:
        Thread(target=self._run, name="TrashCleaner", daemon=True).start()

    def answer(self, accepted: bool) -> None:
        self._accepted = accepted
        self._decision.set()

    def stop(self) -> None:
        with self._lock:
            self._cancelled = True
            self._decision.set()
            if self._process is not None:
                try:
                    self._process.kill()
                except OSError:
                    pass

    def _wait_for_answer(self, notify: Callable, data: dict) -> bool:
        with self._lock:
            if self._cancelled:
                return False
            self._decision.clear()
        notify(self, data)
        self._decision.wait()
        return not self._cancelled and self._accepted

    def _run(self) -> None:
        result = None
        error = None
        try:
            with self._lock:
                if self._cancelled:
                    return
                use_request = bool(self._custom or self._exclusions or self._hidden
                                   or self.reporting.enabled or not self.reporting.log_errors)
                args = ["--request"] if use_request else [
                    "--targets", ",".join(self._selection.targets), "--min-age", str(self._selection.age_days)
                ]
                self._process = subprocess.Popen(
                    [str(self._executable), *args],
                    stdin=subprocess.PIPE, stdout=subprocess.PIPE,
                    stderr=subprocess.STDOUT, text=True, encoding="utf-8", errors="replace",
                    creationflags=subprocess.CREATE_NO_WINDOW,
                )
                process = self._process
            with process:
                try:
                    if use_request:
                        process.stdin.write(json.dumps({
                            "targets": self._selection.targets,
                            "minimumAgeDays": self._selection.age_days,
                            "customFolders": [folder.to_json() for folder in self._custom],
                            "exclusions": self._exclusions,
                            "hiddenTargets": self._hidden,
                            "reporting": self.reporting.to_json(),
                        }) + "\n")
                        process.stdin.flush()
                    report = self._read(process, "preview")
                    accepted = self._wait_for_answer(self._preview, report) if self.mode == "preview" else not self._cancelled
                    if accepted:
                        process.stdin.write("clean\n")
                        process.stdin.flush()
                        result = self._read(process, "result")
                        self._handle_completion(process, result)
                    process.stdin.close()
                    if process.wait():
                        raise RuntimeError(f"Engine exit code {process.returncode}")
                finally:
                    if process.poll() is None:
                        process.kill()
        except Exception as failure:
            error = failure
        finally:
            with self._lock:
                self._process = None
                cancelled = self._cancelled
            if not cancelled:
                self._finished(self, result, error)

    def _handle_completion(self, process: subprocess.Popen, result: dict) -> None:
        if not result["ReportAvailable"] or not (self.reporting.show_summary
                                                 or self.reporting.ask_to_save and result["CanSaveReport"]):
            return
        if self._wait_for_answer(self._completion, result) and result["CanSaveReport"]:
            process.stdin.write("save\n")
            process.stdin.flush()
            saved = self._read(process, "report")
            result["ReportStatus"] = saved["ReportStatus"]
            result["ReportPath"] = saved["ReportPath"]

    @staticmethod
    def _read(process: subprocess.Popen, phase: str) -> dict:
        line = process.stdout.readline()
        try:
            message = json.loads(line)
        except ValueError as error:
            details = line.strip() or f"Engine exit code {process.poll()}"
            raise RuntimeError(details) from error
        if not isinstance(message, dict) or message.get("Phase") != phase:
            raise RuntimeError(f"Unexpected engine phase ({phase})")
        if phase in ("result", "report"):
            for key in ("ReportStatus", "ReportPath"):
                if key not in message or (message[key] is not None and not isinstance(message[key], str)):
                    raise RuntimeError("Invalid cleanup report status")
            if phase == "report":
                return message
        if (not isinstance(message.get("Text"), str) or not isinstance(message.get("Summary"), str)
                or type(message.get("Issues")) is not int):
            raise RuntimeError("Invalid engine message")
        if phase == "preview" and type(message.get("CanClean")) is not bool:
            raise RuntimeError("Invalid engine preview")
        if phase == "result" and (not isinstance(message.get("Speech"), str)
                                  or type(message.get("ReportAvailable")) is not bool
                                  or type(message.get("CanSaveReport")) is not bool):
            raise RuntimeError("Invalid engine result")
        return message
