from dataclasses import replace
import math
import os
import subprocess
from threading import Thread
from pathlib import Path
import time
from uuid import uuid4
from zipfile import ZipFile

from configobj import ConfigObj

import core
import globalPluginHandler
import globalVars
import gui
from gui import addonGui, guiHelper, nvdaControls, settingsDialogs
from logHandler import log
from scriptHandler import script
import ui
import wx

from .operation import Operation, read_catalog, request_engine, validate_folder
from .schedule import (
    AGES, ALL_TARGETS, DEFAULT_TARGETS, INTERVALS, MODES, NEVER, STARTUP, STATE_FILE, TARGETS,
    CustomFolder, ExcludedPath, Reporting, Schedule, Selection, is_location_id,
)


TITLE = "Trash cleaner"
ADDON_DIR = Path(__file__).resolve().parents[2]
ENGINE = ADDON_DIR / "engine" / "TrashCleaner.Engine.exe"
SCHEDULE_PATH = ADDON_DIR / STATE_FILE


class TrashCleanerSettings(settingsDialogs.SettingsPanel):
    title = TITLE
    plugin = None

    def makeSettings(self, settingsSizer):
        helper = guiHelper.BoxSizerHelper(self, sizer=settingsSizer)
        self.custom = list(self.plugin.schedule.custom)
        self.hidden = set(self.plugin.schedule.hidden)
        self.exclusions = self.plugin.schedule.exclusions
        try:
            self.factory = read_catalog(ENGINE)
        except (OSError, ValueError):
            log.exception("Trash cleaner could not get individual cleanup paths")
            self.factory = [(key, label, (key,)) for key, label in TARGETS]
            wx.CallAfter(ui.message, "Nie udało się odczytać szczegółowych ścieżek czyszczenia.")
        self.categories = {key: groups for key, _, groups in self.factory}
        self.unavailable = {}
        self.options = self.catalog()
        self.interval = helper.addLabeledControl(
            "Automatyczne &czyszczenie", wx.Choice, choices=[item.label for item in INTERVALS],
        )
        self.interval.SetSelection(next(
            index for index, item in enumerate(INTERVALS) if item.key == self.plugin.schedule.key
        ))
        self.manual_controls = self.add_target_controls(
            helper, "Miejsca czyszczenia &skrótami", "dla skrótów", self.plugin.schedule.manual,
        )
        self.automatic_controls = self.add_target_controls(
            helper, "Miejsca czyszczenia &automatycznego", "dla automatu", self.plugin.schedule.automatic,
        )
        self.active_list = self.manual_controls[0]
        actions = wx.BoxSizer(wx.HORIZONTAL)
        self.add_action(actions, "&Dodaj folder…", lambda event: self.edit_folder(None))
        self.edit = self.add_action(actions, "&Edytuj folder…", lambda event: self.edit_folder(self.selected_folder()))
        self.remove = self.add_action(actions, "Usuń &pozycję", lambda event: self.remove_selected(self.active_list))
        helper.addItem(actions)
        actions = wx.BoxSizer(wx.HORIZONTAL)
        self.remove_all = self.add_action(actions, "Usuń w&szystkie", lambda event: self.replace_catalog(False))
        self.add_action(actions, "Przywróć &fabryczne", lambda event: self.replace_catalog(True))
        self.add_action(actions, "W&yjątki…", lambda event: self.edit_exclusions())
        helper.addItem(actions)
        reporting = self.plugin.schedule.reporting
        self.show_summary = wx.CheckBox(self, label="Pokaż po&dsumowanie po czyszczeniu")
        self.auto_save_report = wx.CheckBox(self, label="Zapisuj raport auto&matycznie")
        self.ask_to_save_report = wx.CheckBox(self, label="Pyta&j o zapisanie raportu po czyszczeniu")
        self.log_errors = wx.CheckBox(self, label="Zapisuj &dziennik błędów w Dokumentach")
        for control, checked in ((self.show_summary, reporting.show_summary),
                                 (self.auto_save_report, reporting.auto_save),
                                 (self.ask_to_save_report, reporting.ask_to_save),
                                 (self.log_errors, reporting.log_errors)):
            control.SetValue(checked)
            helper.addItem(control)
        self.update_actions()

    def catalog(self):
        return [(key, label) for key, label, groups in self.factory
                if key not in self.hidden and not all(group in self.hidden for group in groups)] + [
            (folder.id, folder.label) for folder in self.custom
        ]

    def add_action(self, row, label, handler):
        button = wx.Button(self, label=label)
        button.Bind(wx.EVT_BUTTON, handler)
        row.Add(button, flag=wx.RIGHT, border=6)
        return button

    def add_target_controls(self, helper, label, scope, selection):
        target_list = helper.addLabeledControl(
            label, nvdaControls.CustomCheckListBox, choices=[label for _, label in self.options],
            size=self.FromDIP(wx.Size(-1, 105)), style=wx.LB_HSCROLL,
        )
        self.unavailable[target_list] = tuple(key for key in selection.targets
                                              if is_location_id(key) and key not in self.categories)
        target_list.CheckedItems = self.checked_indices(selection.targets)
        if self.options:
            target_list.Select(0)
        target_list.Bind(wx.EVT_SET_FOCUS, lambda event: self.on_selection(event, target_list))
        target_list.Bind(wx.EVT_LISTBOX, lambda event: self.on_selection(event, target_list))
        target_list.Bind(wx.EVT_KEY_DOWN, lambda event: self.on_key(event, target_list))
        actions = wx.BoxSizer(wx.HORIZONTAL)
        select_all = wx.Button(self, label=f"Zaznacz wszystkie {scope}")
        clear_all = wx.Button(self, label=f"Odznacz wszystkie {scope}")
        select_all.Bind(wx.EVT_BUTTON, lambda event: self.set_all_targets(target_list, True, scope))
        clear_all.Bind(wx.EVT_BUTTON, lambda event: self.set_all_targets(target_list, False, scope))
        actions.Add(select_all, flag=wx.RIGHT, border=6)
        actions.Add(clear_all)
        helper.addItem(actions)
        age = helper.addLabeledControl(
            f"Minimalny wiek plików w Temp i cache {scope}", wx.Choice, choices=[label for _, label in AGES],
        )
        age.SetSelection(next(index for index, (days, _) in enumerate(AGES) if days == selection.age_days))
        return target_list, age

    @staticmethod
    def set_all_targets(target_list, selected: bool, scope: str):
        target_list.CheckedItems = list(range(target_list.GetCount())) if selected else []
        action = "Zaznaczono" if selected else "Odznaczono"
        ui.message(f"{action} wszystkie miejsca czyszczenia {scope}.")

    def read_selection(self, controls):
        target_list, age = controls
        return Selection(
            tuple(key for index, (key, _) in enumerate(self.options) if target_list.IsChecked(index))
            + self.unavailable[target_list],
            AGES[age.GetSelection()][0],
        )

    def checked_indices(self, selected):
        return [index for index, (key, _) in enumerate(self.options)
                if key in selected or any(group in selected for group in self.categories.get(key, ()))]

    def on_selection(self, event, target_list):
        self.active_list = target_list
        self.update_actions()
        event.Skip()

    def on_key(self, event, target_list):
        if event.GetKeyCode() == wx.WXK_DELETE and event.GetModifiers() == wx.MOD_NONE:
            self.remove_selected(target_list)
        else:
            event.Skip()

    def selected_folder(self):
        index = self.active_list.GetSelection()
        return (next((folder for folder in self.custom if folder.id == self.options[index][0]), None)
                if 0 <= index < len(self.options) else None)

    def update_actions(self):
        self.edit.Enable(self.selected_folder() is not None)
        self.remove.Enable(self.active_list.GetSelection() != wx.NOT_FOUND)
        self.remove_all.Enable(bool(self.options))

    def refresh_catalog(self, manual, automatic, select_key=None):
        self.options = self.catalog()
        for (target_list, _), checked in (
            (self.manual_controls, manual), (self.automatic_controls, automatic)
        ):
            selection = target_list.GetSelection()
            target_list.Set([label for _, label in self.options])
            target_list.CheckedItems = self.checked_indices(checked)
            if self.options:
                index = next((index for index, (key, _) in enumerate(self.options) if key == select_key),
                             max(0, min(selection, len(self.options) - 1)))
                target_list.SetSelection(index)
        self.active_list.SetFocus()
        self.update_actions()

    def selections(self):
        return (set(self.read_selection(self.manual_controls).targets),
                set(self.read_selection(self.automatic_controls).targets))

    def edit_folder(self, current):
        with CustomFolderDialog(self, current, self.custom) as dialog:
            if dialog.ShowModal() != wx.ID_OK:
                return
            folder = dialog.folder
        manual, automatic = self.selections()
        if current is None:
            self.custom.append(folder)
            manual.add(folder.id)
        else:
            self.custom[self.custom.index(current)] = folder
        self.refresh_catalog(manual, automatic, folder.id)

    def edit_exclusions(self):
        with ExclusionsDialog(self, self.exclusions) as dialog:
            if dialog.ShowModal() == wx.ID_OK:
                self.exclusions = tuple(dialog.entries)

    def remove_selected(self, target_list):
        index = target_list.GetSelection()
        if not 0 <= index < len(self.options):
            return
        self.active_list = target_list
        key, label = self.options[index]
        manual, automatic = self.selections()
        if key in self.categories:
            self.hidden.add(key)
        else:
            self.custom = [folder for folder in self.custom if folder.id != key]
        self.refresh_catalog(manual - {key}, automatic - {key})
        ui.message(f"Usunięto z list czyszczenia. {label}")

    def replace_catalog(self, restore):
        question = ("Przywrócić fabryczne pozycje i zaznaczenia na obu listach "
                    "oraz usunąć własne foldery z ustawień?" if restore
                    else "Usunąć wszystkie pozycje z obu list czyszczenia?")
        if wx.MessageBox(question, TITLE, wx.YES_NO | wx.NO_DEFAULT | wx.ICON_QUESTION, self) != wx.YES:
            return
        self.custom.clear()
        self.unavailable = {target_list: () for target_list in self.unavailable}
        self.hidden = set() if restore else set(ALL_TARGETS)
        checked = set(DEFAULT_TARGETS) if restore else set()
        self.refresh_catalog(checked, checked)
        ui.message("Przywrócono pozycje fabryczne." if restore else "Usunięto wszystkie pozycje z list.")

    def onSave(self):
        plugin = self.plugin
        if plugin is None:
            return
        try:
            plugin.save_settings(
                INTERVALS[self.interval.GetSelection()].key,
                self.read_selection(self.manual_controls), self.read_selection(self.automatic_controls),
                tuple(self.custom), tuple(sorted(self.hidden)), self.exclusions,
                Reporting(self.show_summary.GetValue(), self.auto_save_report.GetValue(),
                          self.ask_to_save_report.GetValue(), self.log_errors.GetValue()),
            )
        except OSError:
            log.exception("Trash cleaner could not save the schedule")
            wx.MessageBox("Nie udało się zapisać harmonogramu Trash cleaner.", TITLE, wx.OK | wx.ICON_ERROR, self)


class ExclusionsDialog(wx.Dialog):
    def __init__(self, parent, exclusions):
        super().__init__(parent, title="Wyjątki czyszczenia")
        self.entries = list(exclusions)
        helper = guiHelper.BoxSizerHelper(self, orientation=wx.VERTICAL)
        self.exclusions = helper.addLabeledControl("Wykluczone pliki i &foldery", wx.ListBox,
                                                    choices=[item.label for item in self.entries],
                                                    size=self.FromDIP(wx.Size(525, 140)), style=wx.LB_HSCROLL)
        self.exclusions.Bind(wx.EVT_KEY_DOWN, self.on_key)
        self.exclusions.Bind(wx.EVT_LISTBOX, self.on_selection)
        actions = wx.BoxSizer(wx.HORIZONTAL)
        add = wx.Button(self, label="&Dodaj wyjątek…")
        self.edit = wx.Button(self, label="&Edytuj wyjątek…")
        self.remove = wx.Button(self, label="Usuń &wyjątek")
        files = wx.Button(self, label="Dodaj &pliki…")
        add.Bind(wx.EVT_BUTTON, lambda event: self.edit_entry(wx.NOT_FOUND))
        self.edit.Bind(wx.EVT_BUTTON, lambda event: self.edit_entry(self.exclusions.GetSelection()))
        self.remove.Bind(wx.EVT_BUTTON, self.on_remove)
        files.Bind(wx.EVT_BUTTON, self.on_files)
        for button in (add, self.edit, self.remove, files):
            actions.Add(button, flag=wx.RIGHT, border=6)
        helper.addItem(actions)
        buttons = self.CreateStdDialogButtonSizer(wx.OK | wx.CANCEL)
        save = wx.FindWindowById(wx.ID_OK, self)
        save.SetLabel("&Zapisz wyjątki")
        save.Bind(wx.EVT_BUTTON, lambda event: self.EndModal(wx.ID_OK))
        wx.FindWindowById(wx.ID_CANCEL, self).SetLabel("&Anuluj")
        helper.addItem(buttons)
        layout = wx.BoxSizer(wx.VERTICAL)
        layout.Add(helper.sizer, proportion=1, flag=wx.EXPAND | wx.ALL, border=10)
        self.SetSizerAndFit(layout)
        self.CentreOnParent()
        if self.entries:
            self.exclusions.SetSelection(0)
            self.exclusions.SetFocus()
        else:
            add.SetFocus()
        self.update_actions()

    def update_actions(self):
        selected = self.exclusions.GetSelection() != wx.NOT_FOUND
        self.edit.Enable(selected)
        self.remove.Enable(selected)

    def on_selection(self, event):
        self.update_actions()
        event.Skip()

    def edit_entry(self, index):
        current = None if index == wx.NOT_FOUND else self.entries[index]
        with ExcludedPathDialog(self, current, self.entries) as dialog:
            if dialog.ShowModal() != wx.ID_OK:
                return
            entry = dialog.entry
        if current is None:
            self.entries.append(entry)
            index = self.exclusions.Append(entry.label)
        else:
            self.entries[index] = entry
            self.exclusions.SetString(index, entry.label)
        self.select_entry(index)

    def on_files(self, event):
        with wx.FileDialog(self, "Wybierz pliki", style=wx.FD_OPEN | wx.FD_FILE_MUST_EXIST | wx.FD_MULTIPLE) as picker:
            if picker.ShowModal() == wx.ID_OK:
                for path in picker.GetPaths():
                    try:
                        canonical = request_engine(ENGINE, "--validate-exclusion", path)["Path"]
                    except (OSError, ValueError, KeyError) as error:
                        wx.MessageBox(str(error), TITLE, wx.OK | wx.ICON_ERROR, self)
                        continue
                    index = next((index for index, entry in enumerate(self.entries)
                                  if entry.path.casefold() == canonical.casefold()), None)
                    if index is None:
                        entry = ExcludedPath(canonical)
                        self.entries.append(entry)
                        index = self.exclusions.Append(entry.label)
                    self.select_entry(index)

    def select_entry(self, index):
        self.exclusions.SetSelection(index)
        self.exclusions.SetFocus()
        self.update_actions()

    def on_key(self, event):
        if event.GetKeyCode() == wx.WXK_DELETE and event.GetModifiers() == wx.MOD_NONE:
            self.on_remove(event)
        else:
            event.Skip()

    def on_remove(self, event):
        index = self.exclusions.GetSelection()
        if index != wx.NOT_FOUND:
            del self.entries[index]
            self.exclusions.Delete(index)
            self.select_entry(min(index, len(self.entries) - 1))


class PathEditorDialog(wx.Dialog):
    def __init__(self, parent, title, entry_type, current, include_files):
        super().__init__(parent, title=title)
        self.current = current
        self.fields = guiHelper.BoxSizerHelper(self, orientation=wx.VERTICAL)
        self.description = self.fields.addLabeledControl("&Opis", wx.TextCtrl,
                                                           value=current.description if current else "")
        self.fields.addItem(wx.StaticText(self, label=f"Ś&cieżka {entry_type}"))
        row = wx.BoxSizer(wx.HORIZONTAL)
        self.path = wx.TextCtrl(self, value=current.path if current else "", name=f"Ścieżka {entry_type}",
                                size=self.FromDIP(wx.Size(420, -1)))
        self.browse = wx.Button(self, label="&Przeglądaj…")
        self.browse.Bind(wx.EVT_BUTTON, self.on_browse if include_files else self.browse_folder)
        row.Add(self.path, proportion=1, flag=wx.RIGHT | wx.ALIGN_CENTER_VERTICAL, border=6)
        row.Add(self.browse, flag=wx.ALIGN_CENTER_VERTICAL)
        self.fields.addItem(row)

    def add_actions(self, label, save_handler):
        buttons = self.CreateStdDialogButtonSizer(wx.OK | wx.CANCEL)
        save = wx.FindWindowById(wx.ID_OK, self)
        save.SetLabel(label)
        save.Bind(wx.EVT_BUTTON, save_handler)
        wx.FindWindowById(wx.ID_CANCEL, self).SetLabel("&Anuluj")
        self.fields.addItem(buttons)
        sizer = wx.BoxSizer(wx.VERTICAL)
        sizer.Add(self.fields.sizer, proportion=1, flag=wx.ALL | wx.EXPAND, border=10)
        self.SetSizerAndFit(sizer)
        self.CentreOnParent()
        self.description.SetFocus()

    def on_browse(self, event):
        menu = wx.Menu()
        try:
            file = menu.Append(wx.ID_ANY, "Wybierz &plik…")
            folder = menu.Append(wx.ID_ANY, "Wybierz &folder…")
            menu.Bind(wx.EVT_MENU, self.browse_file, file)
            menu.Bind(wx.EVT_MENU, self.browse_folder, folder)
            self.browse.PopupMenu(menu, 0, self.browse.GetSize().height)
        finally:
            menu.Destroy()

    def browse_file(self, event):
        with wx.FileDialog(self, "Wybierz plik", style=wx.FD_OPEN | wx.FD_FILE_MUST_EXIST) as picker:
            if picker.ShowModal() == wx.ID_OK:
                self.path.SetValue(picker.GetPath())
        self.path.SetFocus()

    def browse_folder(self, event):
        with wx.DirDialog(self, "Wybierz folder", defaultPath=self.path.GetValue(),
                          style=wx.DD_DEFAULT_STYLE | wx.DD_DIR_MUST_EXIST) as picker:
            if picker.ShowModal() == wx.ID_OK:
                self.path.SetValue(picker.GetPath())
        self.path.SetFocus()

    def show_path_error(self, message):
        wx.MessageBox(message, TITLE, wx.OK | wx.ICON_ERROR, self)
        self.path.SetFocus()


class ExcludedPathDialog(PathEditorDialog):
    def __init__(self, parent, current, existing):
        super().__init__(parent, "Dodaj wyjątek" if current is None else "Edytuj wyjątek", "wyjątku",
                         current, include_files=True)
        self.entry = None
        self.existing = existing
        self.add_actions("&Zapisz wyjątek", self.on_save)

    def on_save(self, event):
        try:
            canonical = request_engine(ENGINE, "--validate-exclusion", self.path.GetValue().strip())["Path"]
            if any(other is not self.current and other.path.casefold() == canonical.casefold() for other in self.existing):
                raise ValueError("Ten wyjątek już jest na liście.")
        except (OSError, ValueError, KeyError) as error:
            self.show_path_error(str(error))
            return
        self.entry = ExcludedPath(canonical, self.description.GetValue().strip())
        self.EndModal(wx.ID_OK)


class CustomFolderDialog(PathEditorDialog):
    def __init__(self, parent, current, existing):
        super().__init__(parent, "Dodaj własny folder" if current is None else "Edytuj własny folder", "folderu",
                         current, include_files=False)
        self.existing = existing
        self.folder = None
        self.mode = self.fields.addLabeledControl("&Tryb czyszczenia", wx.Choice, choices=[label for _, label in MODES])
        self.mode.SetSelection(0 if current and current.mode == "all" else 1)
        self.add_actions("&Zapisz folder", self.on_save)

    def on_save(self, event):
        folder = CustomFolder(self.current.id if self.current else f"custom:{uuid4().hex}",
                              self.path.GetValue().strip(), MODES[self.mode.GetSelection()][0],
                              self.description.GetValue().strip())
        try:
            canonical = (self.current.path if self.current and self.current.path.casefold() == folder.path.casefold()
                         else validate_folder(ENGINE, folder))
            if any(other.id != folder.id and other.path.casefold() == canonical.casefold() for other in self.existing):
                raise ValueError("Ten folder już jest na liście.")
        except ValueError as error:
            message = str(error)
        except (OSError, TimeoutError, KeyError):
            message = "Nie udało się sprawdzić folderu."
        else:
            self.folder = replace(folder, path=canonical)
            self.EndModal(wx.ID_OK)
            return
        self.show_path_error(message)


class ReportDialog(wx.Dialog):
    def __init__(self, parent, summary: str, text: str, can_clean: bool):
        super().__init__(parent, title="Trash cleaner — raport", style=wx.DEFAULT_DIALOG_STYLE | wx.RESIZE_BORDER)
        sizer = wx.BoxSizer(wx.VERTICAL)
        self.summary = wx.StaticText(self, label=summary)
        self.summary.Wrap(self.FromDIP(480))
        sizer.Add(self.summary, flag=wx.EXPAND | wx.ALL, border=10)
        label = wx.StaticText(self, label="Szczegóły &raportu")
        self.report = wx.TextCtrl(self, value=text, style=wx.TE_MULTILINE | wx.TE_READONLY, name="Raport")
        sizer.Add(label, flag=wx.TOP | wx.LEFT | wx.RIGHT, border=10)
        sizer.Add(self.report, proportion=1, flag=wx.EXPAND | wx.ALL, border=10)

        buttons = wx.StdDialogButtonSizer()
        if can_clean:
            accept = wx.Button(self, wx.ID_YES, "&Usuń trwale")
            decline = wx.Button(self, wx.ID_NO, "&Nie usuwaj")
            buttons.AddButton(accept)
            buttons.AddButton(decline)
            self.SetAffirmativeId(wx.ID_YES)
            self.SetEscapeId(wx.ID_NO)
            accept.Bind(wx.EVT_BUTTON, lambda event: self.EndModal(wx.ID_YES))
        else:
            decline = wx.Button(self, wx.ID_CANCEL, "&Zamknij")
            buttons.AddButton(decline)
            self.SetEscapeId(wx.ID_CANCEL)

        decline.Bind(wx.EVT_BUTTON, lambda event: self.EndModal(decline.GetId()))
        self.decline = decline
        self.decline.SetDefault()
        buttons.Realize()
        sizer.Add(buttons, flag=wx.EXPAND | wx.LEFT | wx.RIGHT | wx.BOTTOM, border=10)
        self.SetSizer(sizer)
        self.SetMinSize(self.FromDIP(wx.Size(525, 305)))
        self.SetSize(self.FromDIP(wx.Size(720, 440)))
        self.CenterOnScreen()

    def show(self) -> int:
        self.report.SetInsertionPoint(0)
        self.decline.SetFocus()
        return self.ShowModal()


class CleanupSummaryDialog(wx.Dialog):
    def __init__(self, parent, message, can_save, status=None, ask=False):
        super().__init__(parent, title="Zapis raportu" if ask else "Podsumowanie czyszczenia")
        layout = wx.BoxSizer(wx.VERTICAL)
        self.summary = wx.StaticText(self, label=message)
        self.summary.Wrap(self.FromDIP(480))
        layout.Add(self.summary, flag=wx.EXPAND | wx.ALL, border=10)
        if status:
            status_label = wx.StaticText(self, label=status)
            status_label.Wrap(self.FromDIP(480))
            layout.Add(status_label, flag=wx.EXPAND | wx.LEFT | wx.RIGHT | wx.BOTTOM, border=10)

        buttons = wx.BoxSizer(wx.HORIZONTAL)
        decline = wx.ID_NO if ask else wx.ID_OK
        self.ok = wx.Button(self, decline, "&Nie zapisuj" if ask else "OK")
        self.save = wx.Button(self, wx.ID_SAVE, "Zapisz &raport")
        self.ok.Bind(wx.EVT_BUTTON, lambda event: self.EndModal(decline))
        self.save.Bind(wx.EVT_BUTTON, lambda event: self.EndModal(wx.ID_SAVE))
        self.save.Enable(can_save)
        buttons.Add(self.ok, flag=wx.RIGHT, border=6)
        buttons.Add(self.save)
        layout.Add(buttons, flag=wx.ALIGN_RIGHT | wx.LEFT | wx.RIGHT | wx.BOTTOM, border=10)
        self.SetAffirmativeId(decline)
        self.SetEscapeId(decline)
        self.SetSizerAndFit(layout)
        self.CentreOnParent()
        self.ok.SetDefault()
        self.ok.SetFocus()


class GlobalPlugin(globalPluginHandler.GlobalPlugin):
    def __init__(self):
        super().__init__()
        self._active = not (globalVars.appArgs.secure or globalVars.appArgs.launcher)
        self._startup_pending = False
        self._timer = None
        self._operation = None
        self._dialog = None
        self._error_reported = False
        self._last_notes = ""
        self._updating = False
        self._update_installed = False
        self._menu_item = None
        self.schedule = Schedule(NEVER, manual=Selection(()), automatic=Selection(()))
        if not self._active:
            return

        try:
            self.schedule = Schedule.read(SCHEDULE_PATH)
        except (OSError, ValueError):
            log.exception("Trash cleaner could not read the schedule")
            wx.CallAfter(self._report_schedule_error)

        TrashCleanerSettings.plugin = self
        settingsDialogs.NVDASettingsDialog.categoryClasses.append(TrashCleanerSettings)
        core.postNvdaStartup.register(self._on_startup)
        wx.CallAfter(self._add_tools_menu)
        wx.CallAfter(self._arm)

    def terminate(self):
        if self._active:
            self._active = False
            core.postNvdaStartup.unregister(self._on_startup)
            settingsDialogs.NVDASettingsDialog.categoryClasses.remove(TrashCleanerSettings)
            TrashCleanerSettings.plugin = None
            self._stop_timer()
            if self._menu_item is not None:
                gui.mainFrame.sysTrayIcon.toolsMenu.Destroy(self._menu_item)
                self._menu_item = None
            if self._operation is not None:
                self._operation.stop()
            if self._dialog and self._dialog.IsModal():
                self._dialog.EndModal(wx.ID_CANCEL)
        super().terminate()

    def _add_tools_menu(self):
        if not self._active:
            return
        menu = wx.Menu()
        for label, action in (
            ("&Ostatnie uwagi", self._show_notes),
            ("Otwórz &dziennik czyszczenia", self._open_error_log),
            ("&Sprawdź aktualizacje…", self._check_update),
        ):
            item = menu.Append(wx.ID_ANY, label)
            menu.Bind(wx.EVT_MENU, lambda event, handler=action: wx.CallAfter(handler), item)
        self._menu_item = gui.mainFrame.sysTrayIcon.toolsMenu.AppendSubMenu(menu, TITLE)

    def _show_notes(self):
        if not self._active:
            return
        if self._last_notes:
            ui.browseableMessage(self._last_notes, title="Ostatnie uwagi z czyszczenia")
        else:
            ui.message("Brak uwag z ostatniego czyszczenia w tej sesji.")

    def _open_error_log(self):
        if not self._active:
            return
        try:
            path = Path(request_engine(ENGINE, "--log-path")["Path"])
            if not path.is_file():
                ui.message("W Dokumentach nie ma jeszcze dziennika czyszczenia.")
                return
            subprocess.Popen([str(Path(os.environ["SystemRoot"]) / "System32" / "notepad.exe"), str(path)])
        except (OSError, ValueError):
            log.exception("Trash cleaner could not open its issue log")
            ui.message("Nie udało się otworzyć dziennika czyszczenia.")

    def _run_update_request(self, argument, callback, data=None, timeout=20):
        def run():
            try:
                result = request_engine(ENGINE, argument, data, timeout=timeout)
            except (OSError, ValueError) as error:
                wx.CallAfter(callback, None, error)
            else:
                wx.CallAfter(callback, result, None)
        Thread(target=run, name="TrashCleanerUpdate", daemon=True).start()

    def _check_update(self):
        if not self._active:
            return
        if self._update_installed:
            ui.message("Aktualizacja jest zainstalowana. Uruchom ponownie NVDA.")
            return
        if self._operation is not None or self._updating:
            ui.message("Trash cleaner jest w trakcie pracy.")
            return
        self._updating = True
        self._stop_timer()
        ui.message("Sprawdzanie aktualizacji Trash cleaner.")
        self._run_update_request("--check-addon-update", self._on_update_checked)

    def _update_message(self, message, style=wx.OK | wx.ICON_INFORMATION):
        frame = gui.mainFrame
        frame.prePopup()
        try:
            return gui.messageBox(message, "Aktualizacja Trash cleaner", style, frame)
        finally:
            frame.postPopup()

    def _finish_update(self, error=None):
        self._updating = False
        if self._active:
            if error is not None:
                self._update_message(f"Nie udało się dokończyć aktualizacji. {error}", wx.OK | wx.ICON_ERROR)
            self._arm()

    def _on_update_checked(self, result, error):
        if not self._active:
            return
        if error is not None:
            self._finish_update(error)
            return
        package = result["Package"]
        if package is None:
            self._update_message(f"Masz aktualną wersję {result['Current']}.")
            self._finish_update()
            return
        version = package["Version"]
        answer = self._update_message(
            f"Dostępna jest wersja {version}. Obecna wersja to {result['Current']}. Czy pobrać aktualizację?",
            wx.YES_NO | wx.NO_DEFAULT | wx.ICON_QUESTION,
        )
        if answer != wx.YES or not self._active:
            self._finish_update()
            return
        ui.message(f"Pobieranie aktualizacji {version}.")
        self._run_update_request("--download-addon-update",
                                 lambda downloaded, failure: self._on_update_downloaded(version, downloaded, failure),
                                 [version, package["Digest"]], timeout=65)

    def _on_update_downloaded(self, version, result, error):
        if error is not None:
            self._finish_update(error)
            return
        try:
            if self._active:
                path = result["Path"]
                with ZipFile(path) as package:
                    if package.getinfo("manifest.ini").file_size > 65536:
                        raise ValueError("Manifest dodatku jest za duży.")
                    manifest = ConfigObj(package.read("manifest.ini").decode("utf-8-sig").splitlines())
                if manifest.get("name") != "trashCleaner" or manifest.get("version") != version:
                    raise ValueError("Nazwa lub wersja dodatku różni się od wydania na GitHubie.")

                frame = gui.mainFrame
                frame.prePopup()
                try:
                    self._update_installed = addonGui.installAddon(frame, path)
                finally:
                    frame.postPopup()
        except Exception as failure:
            error = failure
        finally:
            self._run_update_request("--archive-addon-update",
                                     lambda archived, failure: self._on_update_archived(error, failure),
                                     [version, result["Token"]])

    def _on_update_archived(self, install_error, archive_error):
        if archive_error is not None and self._active:
            self._update_message(f"Nie udało się przenieść paczki do Trash. {archive_error}", wx.OK | wx.ICON_WARNING)
        self._finish_update(install_error)
        if self._active and self._update_installed and self._update_message(
            "Aktualizacja została zainstalowana. Czy teraz uruchomić ponownie NVDA?",
            wx.YES_NO | wx.NO_DEFAULT | wx.ICON_QUESTION,
        ) == wx.YES:
            core.restart()

    def save_settings(self, key: str, manual: Selection, automatic: Selection,
                      custom: tuple[CustomFolder, ...] = (), hidden: tuple[str, ...] = (),
                      exclusions: tuple[ExcludedPath, ...] = (), reporting: Reporting = Reporting()) -> None:
        interval_changed = key != self.schedule.key
        if interval_changed:
            schedule = Schedule.starting_at(key, time.time(), manual, automatic, custom, hidden, exclusions, reporting)
        else:
            schedule = replace(self.schedule, manual=manual, automatic=automatic, custom=custom, hidden=hidden,
                               exclusions=exclusions, reporting=reporting)
        if schedule == self.schedule:
            try:
                if Schedule.read(SCHEDULE_PATH) == schedule:
                    return
            except (OSError, ValueError):
                pass
        schedule.write(SCHEDULE_PATH)
        self.schedule = schedule
        if interval_changed or not automatic.targets:
            self._startup_pending = False
        self._arm()

    def _report_schedule_error(self) -> None:
        if self._active:
            ui.message("Nie udało się odczytać harmonogramu Trash cleaner. Automatyczne czyszczenie jest wyłączone.")

    def _on_startup(self) -> None:
        self._startup_pending = self.schedule.key == STARTUP and bool(self.schedule.automatic.targets)
        self._arm()

    def _stop_timer(self) -> None:
        if self._timer is not None:
            self._timer.Stop()
            self._timer = None

    def _arm(self) -> None:
        self._stop_timer()
        if not self._active or self._updating or self._operation is not None or not self.schedule.automatic.targets:
            return
        if self._startup_pending:
            delay = 1
        elif self.schedule.due is not None:
            seconds = min(self.schedule.due - time.time(), 60)
            delay = max(1, math.ceil(seconds * 1000))
        else:
            return
        self._timer = wx.CallLater(delay, self._on_timer)

    def _on_timer(self) -> None:
        self._timer = None
        if not self._active or self._updating or self._operation is not None or not self.schedule.automatic.targets:
            return
        now = time.time()
        if self._startup_pending:
            self._startup_pending = False
        elif self.schedule.due is not None and self.schedule.due <= now:
            next_schedule = Schedule.starting_at(
                self.schedule.key, now, self.schedule.manual, self.schedule.automatic,
                self.schedule.custom, self.schedule.hidden,
                self.schedule.exclusions, self.schedule.reporting,
            )
            try:
                next_schedule.write(SCHEDULE_PATH)
            except OSError:
                log.exception("Trash cleaner could not save the next automatic cleanup time")
                ui.message("Trash cleaner wstrzymał automat. Zapis terminu czyszczenia się nie powiódł.")
                return
            self.schedule = next_schedule
        else:
            self._arm()
            return
        self._start("automatic")

    @script(
        description="Pokazuje raport Trash cleaner i pyta o potwierdzenie czyszczenia.",
        category=TITLE,
        gesture="kb:NVDA+delete",
    )
    def script_showTrashReport(self, gesture):
        self._start("preview")

    @script(
        description="Czyści Trash bez pytania i odczytuje wyniki.",
        category=TITLE,
        gesture="kb:NVDA+shift+delete",
    )
    def script_cleanTrashNow(self, gesture):
        self._start("quick")

    def _start(self, mode: str) -> None:
        if not self._active:
            return
        if self._operation is not None or self._updating:
            if mode != "automatic":
                ui.message("Trash cleaner jest w trakcie pracy.")
            return
        self._stop_timer()
        selection = self.schedule.automatic if mode == "automatic" else self.schedule.manual
        operation = Operation(
            mode, ENGINE, selection,
            lambda *args: wx.CallAfter(self._show_preview, *args),
            lambda *args: wx.CallAfter(self._show_completion, *args),
            lambda *args: wx.CallAfter(self._on_finished, *args),
            custom=self.schedule.custom,
            exclusions=self.schedule.exclusions,
            hidden=self.schedule.hidden,
            reporting=self.schedule.reporting,
        )
        self._operation = operation
        operation.start()

    def _show_preview(self, operation: Operation, data: dict) -> None:
        accepted = False
        frame = gui.mainFrame
        try:
            if not self._active or self._operation is not operation:
                return
            frame.prePopup()
            try:
                self._dialog = ReportDialog(frame, data["Summary"], data["Text"], data["CanClean"])
                with self._dialog as dialog:
                    accepted = dialog.show() == wx.ID_YES and data["CanClean"]
            finally:
                frame.postPopup()
        except Exception:
            log.exception("Trash cleaner could not open its report dialog")
            if self._active:
                ui.message("Nie udało się otworzyć raportu Trash cleaner.")
        finally:
            self._dialog = None
            operation.answer(accepted and self._active)

    def _show_completion(self, operation: Operation, result: dict) -> None:
        save = False
        frame = gui.mainFrame
        try:
            if not self._active or self._operation is not operation:
                return
            frame.prePopup()
            try:
                if operation.reporting.show_summary:
                    self._dialog = CleanupSummaryDialog(frame, result["Summary"], result["CanSaveReport"],
                                                        result["ReportStatus"])
                    with self._dialog as dialog:
                        save = dialog.ShowModal() == wx.ID_SAVE and result["CanSaveReport"]
                    self._dialog = None
                    operation.presented_result = True
                if self._active and operation.reporting.ask_to_save and result["CanSaveReport"] and not save:
                    prompt = "Czy zapisać raport z czyszczenia w Dokumentach?"
                    if not operation.presented_result:
                        prompt = result["Summary"] + "\n\n" + prompt
                    self._dialog = CleanupSummaryDialog(frame, prompt, can_save=True, ask=True)
                    with self._dialog as dialog:
                        save = dialog.ShowModal() == wx.ID_SAVE
                    operation.presented_result = True
            finally:
                frame.postPopup()
        except Exception:
            log.exception("Trash cleaner could not open the completion dialog")
            if self._active:
                ui.message("Nie udało się otworzyć podsumowania Trash cleaner.")
        finally:
            self._dialog = None
            operation.answer(save and self._active)

    def _on_finished(self, operation: Operation, result: dict | None, error: Exception | None) -> None:
        if not self._active or self._operation is not operation:
            return
        self._operation = None
        if error is not None:
            log.error("Trash cleaner engine failed: %s", error)
            if operation.mode != "automatic" or not self._error_reported:
                ui.message("Błąd Trash cleaner. Szczegóły są w dzienniku NVDA.")
            self._error_reported = True
        elif result is not None:
            self._error_reported = False
            self._last_notes = result["Notes"]
            messages = []
            if result["Issues"]:
                log.warning("Trash cleaner %s cleanup:\n%s", operation.mode, self._last_notes)
            if operation.mode in ("automatic", "quick"):
                if not operation.presented_result:
                    messages.append(result["Summary"])
            elif not operation.presented_result:
                messages.append(" ".join(line for line in result["Speech"].splitlines() if line))
            if self._last_notes:
                messages.append("Szczegóły są w menu Narzędzia, Trash cleaner, Ostatnie uwagi.")
                if result["NotesStatus"]:
                    messages.append(result["NotesStatus"])
            if result["ReportStatus"]:
                messages.append(result["ReportStatus"])
            if messages:
                ui.message(" ".join(messages))
        self._arm()
