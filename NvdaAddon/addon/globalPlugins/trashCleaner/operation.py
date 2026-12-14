import json
from pathlib import Path
import subprocess
from threading import Event, Lock, Thread
from typing import Callable

from .localization import engine_environment, tr
from .schedule import ALL_TARGETS, CustomFolder, ExcludedPath, Reporting, Selection, is_location_id


def request_engine(executable: Path, argument: str, data=None, timeout=5):
    try:
        result = subprocess.run(
            [str(executable), argument], input=json.dumps(data) + "\n" if data is not None else "",
            capture_output=True, text=True, encoding="utf-8", creationflags=subprocess.CREATE_NO_WINDOW,
            timeout=timeout, env=engine_environment(),
        )
    except subprocess.TimeoutExpired as error:
        raise ValueError(tr("Upłynął czas oczekiwania na silnik czyszczenia.")) from error
    if result.returncode:
        raise ValueError(result.stderr.strip() or tr("Silnik czyszczenia zgłosił błąd."))
    return json.loads(result.stdout)


def validate_folder(executable: Path, folder: CustomFolder) -> str:
    return request_engine(executable, "--validate-folder", folder.to_json())["Path"]


def read_catalog(executable: Path):
    rows = request_engine(executable, "--catalog")
    if not isinstance(rows, list) or not all(isinstance(row, dict)
                                               and (is_location_id(row.get("Id")) or row.get("Id") in ALL_TARGETS)
                                               and isinstance(row.get("Label"), str)
                                               and isinstance(row.get("Categories"), list) for row in rows):
        raise ValueError(tr("Nie udało się odczytać fabrycznej listy."))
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
        repair_permissions: bool = False,
        remove_broken_junctions: bool = True,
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
        self.repair_permissions = repair_permissions and mode in ("preview", "interactive")
        self._remove_broken_junctions = remove_broken_junctions
        self.presented_result = False
        self._lock = Lock()
        self._process = None
        self._decision = Event()
        self._answer = (False, False)
        self._selected_locations = ()
        self._cancelled = False

    def start(self) -> None:
        Thread(target=self._run, name="TrashCleaner", daemon=True).start()

    def answer(self, accepted: bool, save_log: bool = False, selected_locations: tuple[int, ...] = ()) -> None:
        self._answer = (accepted, save_log)
        self._selected_locations = selected_locations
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

    def _wait_for_answer(self, notify: Callable, data: dict) -> tuple[bool, bool]:
        with self._lock:
            if self._cancelled:
                return False, False
            self._decision.clear()
        notify(self, data)
        self._decision.wait()
        return (False, False) if self._cancelled else self._answer

    def _run(self) -> None:
        result = None
        error = None
        try:
            with self._lock:
                if self._cancelled:
                    return
                use_request = bool(self._custom or self._exclusions or self._hidden
                                   or self.reporting.enabled or not self.reporting.log_errors
                                   or self.reporting.ask_to_save_log or self.reporting.include_preserved_folders
                                   or not self._remove_broken_junctions or self.repair_permissions)
                args = ["--request"] if use_request else [
                    "--targets", ",".join(self._selection.targets), "--min-age", str(self._selection.age_days)
                ]
                self._process = subprocess.Popen(
                    [str(self._executable), *args],
                    stdin=subprocess.PIPE, stdout=subprocess.PIPE,
                    stderr=subprocess.STDOUT, text=True, encoding="utf-8", errors="replace",
                    creationflags=subprocess.CREATE_NO_WINDOW, env=engine_environment(),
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
                            "removeBrokenJunctions": self._remove_broken_junctions,
                            "repairPermissions": self.repair_permissions,
                        }) + "\n")
                        process.stdin.flush()
                    report = self._read(process, "preview")
                    accepted = not self._cancelled
                    interactive = self.mode == "interactive"
                    if interactive or self.mode == "preview":
                        accepted, _ = self._wait_for_answer(self._preview, report)
                    if accepted and (not interactive or self._selected_locations):
                        repair = self.repair_permissions and report["CanRepairPermissions"]
                        command = "clean-selected" if interactive else "clean"
                        if repair:
                            command += "-repair"
                        process.stdin.write(command + "\n")
                        if interactive:
                            process.stdin.write(json.dumps(self._selected_locations) + "\n")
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
        show_report = result["ReportAvailable"] and (self.reporting.show_summary or result["CanSaveReport"])
        if not (show_report or result["CanSaveLog"]):
            return
        report, issue_log = self._wait_for_answer(self._completion, result)
        command = {
            (True, False): "save",
            (False, True): "save-log",
            (True, True): "save-both",
        }.get((report and result["CanSaveReport"], issue_log and result["CanSaveLog"]))
        if command is not None:
            process.stdin.write(command + "\n")
            process.stdin.flush()
            saved = self._read(process, "report")
            for key in ("ReportStatus", "ReportPath", "NotesStatus"):
                result[key] = saved[key]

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
            for key in ("ReportStatus", "ReportPath", "NotesStatus"):
                if key not in message or (message[key] is not None and not isinstance(message[key], str)):
                    raise RuntimeError("Invalid cleanup save status")
            if phase == "report":
                return message
        if (not isinstance(message.get("Text"), str) or not isinstance(message.get("Summary"), str)
                or type(message.get("Issues")) is not int):
            raise RuntimeError("Invalid engine message")
        if phase == "preview":
            locations = message.get("Locations")
            if (any(type(message.get(key)) is not bool for key in ("CanClean", "CanRepairPermissions"))
                    or not isinstance(locations, list)
                    or not all(isinstance(item, dict) and type(item.get("Index")) is int
                               and isinstance(item.get("Label"), str) for item in locations)):
                raise RuntimeError("Invalid engine preview")
        if phase == "result" and (not isinstance(message.get("Speech"), str)
                                  or type(message.get("ReportAvailable")) is not bool
                                  or type(message.get("CanSaveReport")) is not bool
                                  or type(message.get("CanSaveLog")) is not bool
                                  or not isinstance(message.get("Notes"), str)):
            raise RuntimeError("Invalid engine result")
        return message
