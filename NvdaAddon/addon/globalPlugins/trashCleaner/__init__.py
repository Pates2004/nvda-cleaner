from dataclasses import replace
import math
import os
import subprocess
from threading import Thread
from pathlib import Path
import time
from uuid import uuid4
from zipfile import ZipFile

import addonHandler
import core
import globalPluginHandler
import globalVars
import gui
from gui import addonGui, guiHelper, nvdaControls, settingsDialogs
from logHandler import log
from scriptHandler import script
import ui
import wx

from .localization import tr
from .operation import Operation, read_catalog, request_engine, validate_folder
from .schedule import (
    AGES, ALL_TARGETS, DEFAULT_TARGETS, INTERVALS, MODES, NEVER, STARTUP, STATE_FILE, TARGETS,
    UPDATE_FREQUENCIES, CustomFolder, ExcludedPath, Reporting, Schedule, Selection, UpdatePreferences, is_location_id,
)


TITLE = "NVDA Cleaner"
ADDON_ID = "trashCleaner"
ADDON_DIR = Path(__file__).resolve().parents[2]
ENGINE = ADDON_DIR / "engine" / "TrashCleaner.Engine.exe"
SCHEDULE_PATH = ADDON_DIR / STATE_FILE


class CleanupCheckListBox(nvdaControls.CustomCheckListBox):
    def __init__(self, *args, **kwargs):
        super().__init__(*args, **kwargs)
        self.Bind(wx.EVT_LEFT_DOWN, self._on_row_click)

    def _on_row_click(self, event):
        index = self.HitTest(event.GetPosition())
        if index == wx.NOT_FOUND:
            event.Skip()
            return

        self.SetFocus()
        if not self.HasFocus():
            return

        if self.GetSelection() != index:
            self.SetSelection(index)
            self._send_row_event(wx.EVT_LISTBOX, index)
        self.Check(index, not self.IsChecked(index))
        self._send_row_event(wx.EVT_CHECKLISTBOX, index)

    def _send_row_event(self, binder, index):
        event = wx.CommandEvent(binder.typeId, self.GetId())
        event.SetEventObject(self)
        event.SetInt(index)
        event.SetString(self.GetString(index))
        self.GetEventHandler().ProcessEvent(event)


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
            log.exception("NVDA Cleaner could not get individual cleanup paths")
            self.factory = [(key, tr(label), (key,)) for key, label in TARGETS]
            wx.CallAfter(ui.message, tr("Nie udało się odczytać szczegółowych ścieżek czyszczenia."))
        self.categories = {key: groups for key, _, groups in self.factory}
        self.unavailable = {}
        self.options = self.catalog()
        self.interval = helper.addLabeledControl(
            tr("Automatyczne &czyszczenie"), wx.Choice, choices=[tr(item.label) for item in INTERVALS],
        )
        self.interval.SetSelection(next(
            index for index, item in enumerate(INTERVALS) if item.key == self.plugin.schedule.key
        ))
        self.manual_controls = self.add_target_controls(
            helper, tr("Miejsca czyszczenia &skrótami"), tr("dla skrótów"), self.plugin.schedule.manual,
        )
        self.automatic_controls = self.add_target_controls(
            helper, tr("Miejsca czyszczenia &automatycznego"), tr("dla automatu"), self.plugin.schedule.automatic,
        )
        self.active_list = self.manual_controls[0]
        actions = wx.BoxSizer(wx.HORIZONTAL)
        self.add_action(actions, tr("&Dodaj folder…"), lambda event: self.edit_folder(None))
        self.edit = self.add_action(actions, tr("&Edytuj folder…"), lambda event: self.edit_folder(self.selected_folder()))
        self.remove = self.add_action(actions, tr("Usuń &pozycję"), lambda event: self.remove_selected(self.active_list))
        helper.addItem(actions)
        actions = wx.BoxSizer(wx.HORIZONTAL)
        self.remove_all = self.add_action(actions, tr("Usuń w&szystkie"), lambda event: self.replace_catalog(False))
        self.add_action(actions, tr("Przywróć &fabryczne"), lambda event: self.replace_catalog(True))
        self.add_action(actions, tr("W&yjątki…"), lambda event: self.edit_exclusions())
        helper.addItem(actions)
        reporting = self.plugin.schedule.reporting
        self.include_preserved_folders = wx.CheckBox(
            self, label=tr("Uwzględniaj zachowane foldery pierwszego poziomu w &raporcie"),
        )
        self.show_summary = wx.CheckBox(self, label=tr("Pokaż po&dsumowanie po czyszczeniu"))
        self.auto_save_report = wx.CheckBox(self, label=tr("Zapisuj raport auto&matycznie"))
        self.ask_to_save_report = wx.CheckBox(self, label=tr("Pyta&j o zapisanie raportu po czyszczeniu"))
        self.log_errors = wx.CheckBox(self, label=tr("Zapisuj &dziennik błędów w Dokumentach"))
        self.ask_to_save_log = wx.CheckBox(self, label=tr("Pytaj o zapisanie dziennika &błędów po czyszczeniu"))
        for control, checked in ((self.include_preserved_folders, reporting.include_preserved_folders),
                                 (self.show_summary, reporting.show_summary),
                                 (self.auto_save_report, reporting.auto_save),
                                 (self.ask_to_save_report, reporting.ask_to_save),
                                 (self.log_errors, reporting.log_errors),
                                 (self.ask_to_save_log, reporting.ask_to_save_log)):
            control.SetValue(checked)
            helper.addItem(control)
        self.repair_permissions = wx.CheckBox(self, label=tr("Ponawiaj ręczne usuwanie własnych plików z &blokadą NTFS"))
        self.repair_permissions.SetValue(self.plugin.schedule.repair_permissions)
        helper.addItem(self.repair_permissions)
        self.remove_broken_junctions = wx.CheckBox(self, label=tr("Usuwaj &osierocone dowiązania katalogowe"))
        self.remove_broken_junctions.SetValue(self.plugin.schedule.remove_broken_junctions)
        helper.addItem(self.remove_broken_junctions)

        updates = self.plugin.schedule.updates
        self.update_frequency = helper.addLabeledControl(
            tr("Automatyczne sprawdzanie a&ktualizacji"), wx.Choice,
            choices=[tr(label) for _, label in UPDATE_FREQUENCIES],
        )
        self.update_frequency.SetSelection(next(
            index for index, (hours, _) in enumerate(UPDATE_FREQUENCIES) if hours == updates.hours
        ))
        self.update_on_startup = wx.CheckBox(self, label=tr("Sprawdzaj aktualizacje przy &uruchomieniu NVDA"))
        self.update_on_startup.SetValue(updates.on_startup)
        helper.addItem(self.update_on_startup)
        update_button = wx.Button(self, label=tr("Sprawdź aktuali&zacje…"))
        update_button.Bind(wx.EVT_BUTTON, lambda event: self.plugin._check_update(parent=wx.GetTopLevelParent(self)))
        actions = wx.BoxSizer(wx.HORIZONTAL)
        actions.Add(update_button, flag=wx.RIGHT, border=6)
        self.add_action(actions, tr("Ostatnie &uwagi…"), lambda event: self.plugin._show_notes())
        self.add_action(actions, tr("Otwórz dziennik czy&szczenia"), lambda event: self.plugin._open_error_log())
        helper.addItem(actions)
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
            label, CleanupCheckListBox, choices=[label for _, label in self.options],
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
        select_all = wx.Button(self, label=tr("Zaznacz wszystkie {0}").format(scope))
        clear_all = wx.Button(self, label=tr("Odznacz wszystkie {0}").format(scope))
        select_all.Bind(wx.EVT_BUTTON, lambda event: self.set_all_targets(target_list, True, scope))
        clear_all.Bind(wx.EVT_BUTTON, lambda event: self.set_all_targets(target_list, False, scope))
        actions.Add(select_all, flag=wx.RIGHT, border=6)
        actions.Add(clear_all)
        helper.addItem(actions)
        age = helper.addLabeledControl(
            tr("Minimalny wiek plików w Temp i cache {0}").format(scope), wx.Choice, choices=[tr(label) for _, label in AGES],
        )
        age.SetSelection(next(index for index, (days, _) in enumerate(AGES) if days == selection.age_days))
        return target_list, age

    def set_all_targets(self, target_list, selected: bool, scope: str):
        target_list.CheckedItems = list(range(target_list.GetCount())) if selected else []
        if not selected:
            self.unavailable[target_list] = ()
        action = tr("Zaznaczono") if selected else tr("Odznaczono")
        ui.message(tr("{0} wszystkie miejsca czyszczenia {1}.").format(action, scope))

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
        ui.message(tr("Usunięto z list czyszczenia. {0}").format(label))

    def replace_catalog(self, restore):
        question = (tr("Przywrócić fabryczne pozycje i zaznaczenia na obu listach oraz usunąć własne foldery z ustawień?") if restore
                    else tr("Usunąć wszystkie pozycje z obu list czyszczenia?"))
        if wx.MessageBox(question, TITLE, wx.YES_NO | wx.NO_DEFAULT | wx.ICON_QUESTION, self) != wx.YES:
            return
        self.custom.clear()
        self.unavailable = {target_list: () for target_list in self.unavailable}
        self.hidden = set() if restore else set(ALL_TARGETS)
        checked = set(DEFAULT_TARGETS) if restore else set()
        self.refresh_catalog(checked, checked)
        ui.message(tr("Przywrócono pozycje fabryczne.") if restore else tr("Usunięto wszystkie pozycje z list."))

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
                          self.ask_to_save_report.GetValue(), self.log_errors.GetValue(), self.ask_to_save_log.GetValue(),
                          self.include_preserved_folders.GetValue()),
                UpdatePreferences(UPDATE_FREQUENCIES[self.update_frequency.GetSelection()][0],
                                  self.update_on_startup.GetValue()),
                self.repair_permissions.GetValue(),
                self.remove_broken_junctions.GetValue(),
            )
        except OSError:
            log.exception("NVDA Cleaner could not save the schedule")
            wx.MessageBox(tr("Nie udało się zapisać harmonogramu NVDA Cleaner."), TITLE, wx.OK | wx.ICON_ERROR, self)


class ExclusionsDialog(wx.Dialog):
    def __init__(self, parent, exclusions):
        super().__init__(parent, title=tr("Wyjątki czyszczenia"))
        self.entries = list(exclusions)
        helper = guiHelper.BoxSizerHelper(self, orientation=wx.VERTICAL)
        self.exclusions = helper.addLabeledControl(tr("Wykluczone pliki i &foldery"), wx.ListBox,
                                                    choices=[item.label for item in self.entries],
                                                    size=self.FromDIP(wx.Size(525, 140)), style=wx.LB_HSCROLL)
        self.exclusions.Bind(wx.EVT_KEY_DOWN, self.on_key)
        self.exclusions.Bind(wx.EVT_LISTBOX, self.on_selection)
        actions = wx.BoxSizer(wx.HORIZONTAL)
        add = wx.Button(self, label=tr("&Dodaj wyjątek…"))
        self.edit = wx.Button(self, label=tr("&Edytuj wyjątek…"))
        self.remove = wx.Button(self, label=tr("Usuń &wyjątek"))
        files = wx.Button(self, label=tr("Dodaj &pliki…"))
        add.Bind(wx.EVT_BUTTON, lambda event: self.edit_entry(wx.NOT_FOUND))
        self.edit.Bind(wx.EVT_BUTTON, lambda event: self.edit_entry(self.exclusions.GetSelection()))
        self.remove.Bind(wx.EVT_BUTTON, self.on_remove)
        files.Bind(wx.EVT_BUTTON, self.on_files)
        for button in (add, self.edit, self.remove, files):
            actions.Add(button, flag=wx.RIGHT, border=6)
        helper.addItem(actions)
        buttons = self.CreateStdDialogButtonSizer(wx.OK | wx.CANCEL)
        save = wx.FindWindowById(wx.ID_OK, self)
        save.SetLabel(tr("&Zapisz wyjątki"))
        save.Bind(wx.EVT_BUTTON, lambda event: self.EndModal(wx.ID_OK))
        wx.FindWindowById(wx.ID_CANCEL, self).SetLabel(tr("&Anuluj"))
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
        with wx.FileDialog(self, tr("Wybierz pliki"), style=wx.FD_OPEN | wx.FD_FILE_MUST_EXIST | wx.FD_MULTIPLE) as picker:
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
        self.description = self.fields.addLabeledControl(tr("&Opis"), wx.TextCtrl,
                                                           value=current.description if current else "")
        self.fields.addItem(wx.StaticText(self, label=tr("Ś&cieżka {0}").format(entry_type)))
        row = wx.BoxSizer(wx.HORIZONTAL)
        self.path = wx.TextCtrl(self, value=current.path if current else "", name=tr("Ścieżka {0}").format(entry_type),
                                size=self.FromDIP(wx.Size(420, -1)))
        self.browse = wx.Button(self, label=tr("&Przeglądaj…"))
        self.browse.Bind(wx.EVT_BUTTON, self.on_browse if include_files else self.browse_folder)
        row.Add(self.path, proportion=1, flag=wx.RIGHT | wx.ALIGN_CENTER_VERTICAL, border=6)
        row.Add(self.browse, flag=wx.ALIGN_CENTER_VERTICAL)
        self.fields.addItem(row)

    def add_actions(self, label, save_handler):
        buttons = self.CreateStdDialogButtonSizer(wx.OK | wx.CANCEL)
        save = wx.FindWindowById(wx.ID_OK, self)
        save.SetLabel(label)
        save.Bind(wx.EVT_BUTTON, save_handler)
        wx.FindWindowById(wx.ID_CANCEL, self).SetLabel(tr("&Anuluj"))
        self.fields.addItem(buttons)
        sizer = wx.BoxSizer(wx.VERTICAL)
        sizer.Add(self.fields.sizer, proportion=1, flag=wx.ALL | wx.EXPAND, border=10)
        self.SetSizerAndFit(sizer)
        self.CentreOnParent()
        self.description.SetFocus()

    def on_browse(self, event):
        menu = wx.Menu()
        try:
            file = menu.Append(wx.ID_ANY, tr("Wybierz &plik…"))
            folder = menu.Append(wx.ID_ANY, tr("Wybierz &folder…"))
            menu.Bind(wx.EVT_MENU, self.browse_file, file)
            menu.Bind(wx.EVT_MENU, self.browse_folder, folder)
            self.browse.PopupMenu(menu, 0, self.browse.GetSize().height)
        finally:
            menu.Destroy()

    def browse_file(self, event):
        with wx.FileDialog(self, tr("Wybierz plik"), style=wx.FD_OPEN | wx.FD_FILE_MUST_EXIST) as picker:
            if picker.ShowModal() == wx.ID_OK:
                self.path.SetValue(picker.GetPath())
        self.path.SetFocus()

    def browse_folder(self, event):
        with wx.DirDialog(self, tr("Wybierz folder"), defaultPath=self.path.GetValue(),
                          style=wx.DD_DEFAULT_STYLE | wx.DD_DIR_MUST_EXIST) as picker:
            if picker.ShowModal() == wx.ID_OK:
                self.path.SetValue(picker.GetPath())
        self.path.SetFocus()

    def show_path_error(self, message):
        wx.MessageBox(message, TITLE, wx.OK | wx.ICON_ERROR, self)
        self.path.SetFocus()


class ExcludedPathDialog(PathEditorDialog):
    def __init__(self, parent, current, existing):
        super().__init__(parent, tr("Dodaj wyjątek") if current is None else tr("Edytuj wyjątek"), tr("wyjątku"),
                         current, include_files=True)
        self.entry = None
        self.existing = existing
        self.add_actions(tr("&Zapisz wyjątek"), self.on_save)

    def on_save(self, event):
        try:
            canonical = request_engine(ENGINE, "--validate-exclusion", self.path.GetValue().strip())["Path"]
            if any(other is not self.current and other.path.casefold() == canonical.casefold() for other in self.existing):
                raise ValueError(tr("Ten wyjątek już jest na liście."))
        except (OSError, ValueError, KeyError) as error:
            self.show_path_error(str(error))
            return
        self.entry = ExcludedPath(canonical, self.description.GetValue().strip())
        self.EndModal(wx.ID_OK)


class CustomFolderDialog(PathEditorDialog):
    def __init__(self, parent, current, existing):
        super().__init__(parent, tr("Dodaj własny folder") if current is None else tr("Edytuj własny folder"), tr("folderu"),
                         current, include_files=False)
        self.existing = existing
        self.folder = None
        self.mode = self.fields.addLabeledControl(tr("&Tryb czyszczenia"), wx.Choice, choices=[tr(label) for _, label in MODES])
        self.mode.SetSelection(0 if current and current.mode == "all" else 1)
        self.add_actions(tr("&Zapisz folder"), self.on_save)

    def on_save(self, event):
        folder = CustomFolder(self.current.id if self.current else f"custom:{uuid4().hex}",
                              self.path.GetValue().strip(), MODES[self.mode.GetSelection()][0],
                              self.description.GetValue().strip())
        try:
            canonical = (self.current.path if self.current and self.current.path.casefold() == folder.path.casefold()
                         else validate_folder(ENGINE, folder))
            if any(other.id != folder.id and other.path.casefold() == canonical.casefold() for other in self.existing):
                raise ValueError(tr("Ten folder już jest na liście."))
        except ValueError as error:
            message = str(error)
        except (OSError, TimeoutError, KeyError):
            message = tr("Nie udało się sprawdzić folderu.")
        else:
            self.folder = replace(folder, path=canonical)
            self.EndModal(wx.ID_OK)
            return
        self.show_path_error(message)


class ReportDialog(wx.Dialog):
    def __init__(self, parent, summary: str, text: str, can_clean: bool):
        super().__init__(parent, title=tr("NVDA Cleaner — raport"), style=wx.DEFAULT_DIALOG_STYLE | wx.RESIZE_BORDER)
        sizer = wx.BoxSizer(wx.VERTICAL)
        self.summary = wx.StaticText(self, label=summary)
        self.summary.Wrap(self.FromDIP(480))
        sizer.Add(self.summary, flag=wx.EXPAND | wx.ALL, border=10)
        label = wx.StaticText(self, label=tr("Szczegóły &raportu"))
        self.report = wx.TextCtrl(self, value=text, style=wx.TE_MULTILINE | wx.TE_READONLY, name=tr("Raport"))
        sizer.Add(label, flag=wx.TOP | wx.LEFT | wx.RIGHT, border=10)
        sizer.Add(self.report, proportion=1, flag=wx.EXPAND | wx.ALL, border=10)

        buttons = wx.StdDialogButtonSizer()
        if can_clean:
            accept = wx.Button(self, wx.ID_YES, tr("&Usuń trwale"))
            decline = wx.Button(self, wx.ID_NO, tr("&Nie usuwaj"))
            buttons.AddButton(accept)
            buttons.AddButton(decline)
            self.SetAffirmativeId(wx.ID_YES)
            self.SetEscapeId(wx.ID_NO)
            accept.Bind(wx.EVT_BUTTON, lambda event: self.EndModal(wx.ID_YES))
        else:
            decline = wx.Button(self, wx.ID_CANCEL, tr("&Zamknij"))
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


class InteractiveCleanupDialog(wx.Dialog):
    def __init__(self, parent, data, repair_permissions):
        super().__init__(parent, title=tr("Czyszczenie interaktywne"), style=wx.DEFAULT_DIALOG_STYLE | wx.RESIZE_BORDER)
        self.rows = data["Locations"]
        layout = guiHelper.BoxSizerHelper(self, orientation=wx.VERTICAL)
        message = (tr("Zaznacz miejsca, z których chcesz trwale usunąć pliki.")
                   if self.rows else tr("Brak rzeczy do usunięcia."))
        if data["Issues"]:
            message += tr(" Uwagi ze skanowania — {0}.").format(data['Issues'])
        if repair_permissions and data["CanRepairPermissions"]:
            message += tr(" Przy odmowie dostępu program może tymczasowo zdjąć zakaz usuwania z Twoich plików.")
        summary = wx.StaticText(self, label=message)
        summary.Wrap(self.FromDIP(550))
        layout.addItem(summary)
        self.locations = layout.addLabeledControl(
            tr("&Miejsca do usunięcia"), CleanupCheckListBox, choices=[item["Label"] for item in self.rows],
            size=self.FromDIP(wx.Size(660, 240)), style=wx.LB_HSCROLL,
        )
        self.locations.Bind(wx.EVT_CHECKLISTBOX, self._on_locations_checked)

        buttons = wx.BoxSizer(wx.HORIZONTAL)
        select = wx.Button(self, label=tr("&Zaznacz wszystkie"))
        clear = wx.Button(self, label=tr("&Odznacz wszystkie"))
        self.remove = wx.Button(self, wx.ID_YES, tr("&Usuń wybrane"))
        cancel = wx.Button(self, wx.ID_CANCEL, tr("&Nie usuwaj"))
        select.Enable(bool(self.rows))
        clear.Enable(bool(self.rows))
        select.Bind(wx.EVT_BUTTON, lambda event: self._set_all(True))
        clear.Bind(wx.EVT_BUTTON, lambda event: self._set_all(False))
        self.remove.Bind(wx.EVT_BUTTON, lambda event: self.EndModal(wx.ID_YES))
        cancel.Bind(wx.EVT_BUTTON, lambda event: self.EndModal(wx.ID_CANCEL))
        for button in (select, clear, self.remove, cancel):
            buttons.Add(button, flag=wx.RIGHT, border=6)
        layout.addItem(buttons)
        self.SetSizerAndFit(layout.sizer)
        self.SetMinSize(self.FromDIP(wx.Size(530, 305)))
        self.CentreOnParent()
        self.SetEscapeId(wx.ID_CANCEL)
        cancel.SetDefault()
        self._set_all(True)
        if self.rows:
            self.locations.SetSelection(0)
            self.locations.SetFocus()
        else:
            cancel.SetFocus()

    def _set_all(self, checked):
        for index in range(len(self.rows)):
            self.locations.Check(index, checked)
        self._update_actions()

    def _update_actions(self):
        self.remove.Enable(bool(self.locations.GetCheckedItems()))

    def _on_locations_checked(self, event):
        self._update_actions()
        event.Skip()

    def selected_locations(self):
        return tuple(self.rows[index]["Index"] for index in self.locations.GetCheckedItems())

    def show(self):
        return self.ShowModal()


class CleanupSummaryDialog(wx.Dialog):
    def __init__(self, parent, message, can_save, status=None, ask=False, issue_log=False):
        title = tr("Podsumowanie czyszczenia")
        if ask:
            title = tr("Zapis dziennika błędów") if issue_log else tr("Zapis raportu")
        super().__init__(parent, title=title)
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
        self.ok = wx.Button(self, decline, tr("&Nie zapisuj") if ask else "OK")
        self.save = wx.Button(self, wx.ID_SAVE, tr("Zapisz &dziennik") if issue_log else tr("Zapisz &raport"))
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
        self._settings_error = False
        self._last_notes = ""
        self._updating = False
        self._update_installed = False
        self._update_timer = None
        self._update_parent = None
        self._checking_in_background = False
        self._pending_update = None
        default = Schedule(NEVER)
        self.schedule = replace(default, manual=replace(default.manual, targets=()),
                                automatic=replace(default.automatic, targets=()))
        if not self._active:
            return

        try:
            self.schedule = Schedule.read(SCHEDULE_PATH)
        except (OSError, ValueError):
            self._settings_error = True
            log.exception("NVDA Cleaner could not read the schedule")
            wx.CallAfter(self._report_schedule_error)

        TrashCleanerSettings.plugin = self
        settingsDialogs.NVDASettingsDialog.categoryClasses.append(TrashCleanerSettings)
        core.postNvdaStartup.register(self._on_startup)
        self._arm_update_timer()
        wx.CallAfter(self._arm)

    def terminate(self):
        if self._active:
            self._active = False
            core.postNvdaStartup.unregister(self._on_startup)
            settingsDialogs.NVDASettingsDialog.categoryClasses.remove(TrashCleanerSettings)
            TrashCleanerSettings.plugin = None
            self._stop_timer()
            self._stop_update_timer()
            if self._operation is not None:
                self._operation.stop()
            if self._dialog and self._dialog.IsModal():
                self._dialog.EndModal(wx.ID_CANCEL)
        super().terminate()

    def _show_notes(self):
        if not self._active:
            return
        if self._last_notes:
            ui.browseableMessage(self._last_notes, title=tr("Ostatnie uwagi z czyszczenia"))
        else:
            ui.message(tr("Brak uwag z ostatniego czyszczenia w tej sesji."))

    def _open_error_log(self):
        if not self._active:
            return
        try:
            path = Path(request_engine(ENGINE, "--log-path")["Path"])
            if not path.is_file():
                ui.message(tr("W Dokumentach nie ma jeszcze dziennika czyszczenia."))
                return
            subprocess.Popen([str(Path(os.environ["SystemRoot"]) / "System32" / "notepad.exe"), str(path)])
        except (OSError, ValueError):
            log.exception("NVDA Cleaner could not open its issue log")
            ui.message(tr("Nie udało się otworzyć dziennika czyszczenia."))

    def _run_update_request(self, argument, callback, data=None, timeout=20):
        def run():
            try:
                result = request_engine(ENGINE, argument, data, timeout=timeout)
            except (OSError, ValueError) as error:
                wx.CallAfter(callback, None, error)
            else:
                wx.CallAfter(callback, result, None)
        Thread(target=run, name="TrashCleanerUpdate", daemon=True).start()

    def _stop_update_timer(self):
        if self._update_timer is not None:
            self._update_timer.Stop()
            self._update_timer = None

    def _arm_update_timer(self):
        self._stop_update_timer()
        hours = self.schedule.updates.hours
        if self._active and hours:
            self._update_timer = wx.CallLater(hours * 3600000, self._on_update_timer)

    def _on_update_timer(self):
        self._update_timer = None
        self._arm_update_timer()
        self._check_update_in_background()

    def _check_update_in_background(self):
        if (not self._active or self._updating or self._checking_in_background
                or self._pending_update is not None or self._update_needs_restart()):
            return
        self._checking_in_background = True
        self._run_update_request("--check-addon-update", self._on_background_update)

    def _on_background_update(self, result, error):
        self._checking_in_background = False
        if not self._active:
            return
        if error is not None:
            log.debug("NVDA Cleaner could not check for updates automatically: %s", error)
            return
        if result["Package"] is not None:
            self._pending_update = result
            self._offer_pending_update()

    def _offer_pending_update(self):
        if not self._active or self._pending_update is None:
            return
        updates = self.schedule.updates
        if not (updates.hours or updates.on_startup) or self._update_needs_restart():
            self._pending_update = None
            return
        if self._operation is not None or self._updating:
            return
        result = self._pending_update
        self._pending_update = None
        self._updating = True
        self._stop_timer()
        self._offer_update(result)

    def _update_needs_restart(self):
        return self._update_installed or any(
            addon.name == ADDON_ID and addon.isPendingInstall for addon in addonHandler.getAvailableAddons()
        )

    def _check_update(self, parent=None):
        if not self._active:
            return
        if self._update_needs_restart():
            ui.message(tr("Uruchom ponownie NVDA, aby zastosować aktualizację NVDA Cleaner."))
            return
        if self._operation is not None or self._updating or self._checking_in_background:
            ui.message(tr("NVDA Cleaner jest w trakcie pracy."))
            return
        self._updating = True
        self._update_parent = parent
        self._stop_timer()
        ui.message(tr("Sprawdzanie aktualizacji NVDA Cleaner."))
        self._run_update_request("--check-addon-update", self._on_update_checked)

    def _update_message(self, message, style=wx.OK | wx.ICON_INFORMATION):
        frame = gui.mainFrame
        frame.prePopup()
        try:
            return gui.messageBox(message, tr("Aktualizacja NVDA Cleaner"), style, self._update_parent or frame)
        finally:
            frame.postPopup()

    def _finish_update(self, error=None):
        try:
            if self._active and error is not None:
                self._update_message(tr("Nie udało się dokończyć aktualizacji. {0}").format(error), wx.OK | wx.ICON_ERROR)
        finally:
            self._updating = False
            self._update_parent = None
            if self._active:
                self._arm()

    def _on_update_checked(self, result, error):
        if not self._active:
            return
        if error is not None:
            self._finish_update(error)
            return
        if result["Package"] is None:
            try:
                self._update_message(tr("NVDA Cleaner {0} jest aktualny.").format(result["Current"]))
            finally:
                self._finish_update()
            return
        self._offer_update(result)

    def _offer_update(self, result):
        package = result["Package"]
        version = package["Version"]
        notes = package["Notes"] or tr("Brak informacji o zmianach.")
        prompt = "\n\n".join((
            tr("Dostępna jest wersja {0}. Obecna wersja to {1}.").format(version, result["Current"]),
            tr("Co nowego w tej wersji") + "\n" + notes,
            tr("Czy pobrać i zainstalować aktualizację?"),
        ))
        answer = self._update_message(prompt, wx.YES_NO | wx.NO_DEFAULT | wx.ICON_QUESTION)
        if answer != wx.YES or not self._active:
            self._finish_update()
            return
        ui.message(tr("Pobieranie aktualizacji {0}.").format(version))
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
                        raise ValueError(tr("Manifest dodatku jest za duży."))
                self._install_verified_update(path, version)
        except Exception as failure:
            error = failure
        finally:
            self._run_update_request("--archive-addon-update",
                                     lambda archived, failure: self._on_update_archived(version, error, failure),
                                     [version, result["Token"]])

    def _install_verified_update(self, path, version):
        bundle = addonHandler.AddonBundle(path)
        if bundle.name != ADDON_ID or bundle.manifest["version"] != version:
            raise ValueError(tr("Nazwa lub wersja dodatku różni się od wydania na GitHubie."))
        if not addonHandler.isAddonCompatible(bundle):
            raise ValueError(tr("Aktualizacja jest niezgodna z tą wersją NVDA."))

        existing = [addon for addon in addonHandler.getAvailableAddons() if addon.name == ADDON_ID]
        if any(addon.isPendingInstall for addon in existing):
            ui.message(tr("Uruchom ponownie NVDA, aby zastosować aktualizację NVDA Cleaner."))
            return
        current = next((addon for addon in existing if addon.isInstalled and Path(addon.path).resolve() == ADDON_DIR), None)
        if current is None or current.isPendingRemove:
            raise ValueError(tr("NVDA nie może teraz zastąpić bieżącej instalacji NVDA Cleaner."))
        if tuple(map(int, version.split("."))) <= tuple(map(int, current.manifest["version"].split("."))):
            self._update_message(tr("NVDA Cleaner {0} jest aktualny.").format(current.manifest["version"]))
            return

        frame = gui.mainFrame
        frame.prePopup()
        try:
            # Confirmation has already happened after showing the version and release notes.
            self._update_installed = addonGui._performExternalAddonBundleInstall(self._update_parent or frame, bundle, current)
        finally:
            frame.postPopup()

    def _on_update_archived(self, version, install_error, archive_error):
        restart = False
        try:
            if archive_error is not None and self._active:
                self._update_message(tr("Nie udało się przenieść paczki do Trash. {0}").format(archive_error), wx.OK | wx.ICON_WARNING)
            if self._active and self._update_installed:
                restart = self._update_message(
                    tr("Zainstalowano NVDA Cleaner {0}. Czy teraz uruchomić ponownie NVDA?").format(version),
                    wx.YES_NO | wx.NO_DEFAULT | wx.ICON_QUESTION,
                ) == wx.YES
        finally:
            self._finish_update(install_error)
        if restart and self._active:
            core.restart()

    def save_settings(self, key: str, manual: Selection, automatic: Selection,
                      custom: tuple[CustomFolder, ...] = (), hidden: tuple[str, ...] = (),
                      exclusions: tuple[ExcludedPath, ...] = (), reporting: Reporting = Reporting(),
                      updates: UpdatePreferences | None = None, repair_permissions: bool | None = None,
                      remove_broken_junctions: bool | None = None) -> None:
        if updates is None:
            updates = self.schedule.updates
        if repair_permissions is None:
            repair_permissions = self.schedule.repair_permissions
        if remove_broken_junctions is None:
            remove_broken_junctions = self.schedule.remove_broken_junctions
        update_interval_changed = updates.hours != self.schedule.updates.hours
        interval_changed = key != self.schedule.key
        if interval_changed:
            schedule = Schedule.starting_at(key, time.time(), manual, automatic, custom, hidden, exclusions, reporting,
                                            updates, repair_permissions, remove_broken_junctions)
        else:
            schedule = replace(self.schedule, manual=manual, automatic=automatic, custom=custom, hidden=hidden,
                               exclusions=exclusions, reporting=reporting, updates=updates,
                               repair_permissions=repair_permissions, remove_broken_junctions=remove_broken_junctions)
        if schedule == self.schedule:
            try:
                if Schedule.read(SCHEDULE_PATH) == schedule:
                    return
            except (OSError, ValueError):
                pass
        schedule.write(SCHEDULE_PATH)
        self.schedule = schedule
        self._settings_error = False
        if update_interval_changed:
            self._arm_update_timer()
        if interval_changed or not automatic.targets:
            self._startup_pending = False
        self._arm()

    def _report_schedule_error(self) -> None:
        if self._active:
            ui.message(tr("Nie udało się odczytać harmonogramu NVDA Cleaner. Automatyczne czyszczenie jest wyłączone."))

    def _on_startup(self) -> None:
        self._startup_pending = self.schedule.key == STARTUP and bool(self.schedule.automatic.targets)
        self._arm()
        if self.schedule.updates.on_startup:
            wx.CallAfter(self._check_update_in_background)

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
                self.schedule.exclusions, self.schedule.reporting, self.schedule.updates, self.schedule.repair_permissions,
                self.schedule.remove_broken_junctions,
            )
            try:
                next_schedule.write(SCHEDULE_PATH)
            except OSError:
                log.exception("NVDA Cleaner could not save the next automatic cleanup time")
                ui.message(tr("NVDA Cleaner wstrzymał automat. Zapis terminu czyszczenia się nie powiódł."))
                return
            self.schedule = next_schedule
        else:
            self._arm()
            return
        self._start("automatic")

    @script(
        description=tr("Pokazuje raport NVDA Cleaner i pyta o potwierdzenie czyszczenia."),
        category=TITLE,
        gesture="kb:NVDA+delete",
    )
    def script_showTrashReport(self, gesture):
        self._start("preview")

    @script(
        description=tr("Czyści Trash bez pytania i odczytuje wyniki."),
        category=TITLE,
        gesture="kb:NVDA+shift+delete",
    )
    def script_cleanTrashNow(self, gesture):
        self._start("quick")

    @script(
        description=tr("Otwiera czyszczenie interaktywne i pozwala wybrać zeskanowane miejsca."),
        category=TITLE,
        gesture="kb:control+NVDA+delete",
    )
    def script_interactiveCleanup(self, gesture):
        self._start("interactive")

    def _start(self, mode: str) -> None:
        if not self._active:
            return
        if self._operation is not None or self._updating:
            if mode != "automatic":
                ui.message(tr("NVDA Cleaner jest w trakcie pracy."))
            return
        self._stop_timer()
        selection = self.schedule.automatic if mode == "automatic" else self.schedule.manual
        if mode == "interactive":
            if self._settings_error:
                ui.message(tr("Sprawdź ustawienia NVDA Cleaner przed czyszczeniem interaktywnym."))
                self._arm()
                return
            targets = ALL_TARGETS + tuple(folder.id for folder in self.schedule.custom)
            selection = replace(selection, targets=targets)
        operation = Operation(
            mode, ENGINE, selection,
            lambda *args: wx.CallAfter(self._show_preview, *args),
            lambda *args: wx.CallAfter(self._show_completion, *args),
            lambda *args: wx.CallAfter(self._on_finished, *args),
            custom=self.schedule.custom,
            exclusions=self.schedule.exclusions,
            hidden=self.schedule.hidden,
            reporting=self.schedule.reporting,
            repair_permissions=self.schedule.repair_permissions,
            remove_broken_junctions=self.schedule.remove_broken_junctions,
        )
        self._operation = operation
        operation.start()

    def _show_preview(self, operation: Operation, data: dict) -> None:
        accepted = False
        selected = ()
        frame = gui.mainFrame
        try:
            if not self._active or self._operation is not operation:
                return
            frame.prePopup()
            try:
                if operation.mode == "interactive":
                    self._dialog = InteractiveCleanupDialog(frame, data, operation.repair_permissions)
                    with self._dialog as dialog:
                        if dialog.show() == wx.ID_YES:
                            selected = dialog.selected_locations()
                            accepted = bool(selected)
                else:
                    summary = data["Summary"]
                    if operation.repair_permissions and data["CanRepairPermissions"]:
                        summary += tr("\nPrzy odmowie dostępu program może tymczasowo zdjąć zakaz usuwania z Twoich plików.")
                    self._dialog = ReportDialog(frame, summary, data["Text"], data["CanClean"])
                    with self._dialog as dialog:
                        accepted = dialog.show() == wx.ID_YES and data["CanClean"]
            finally:
                frame.postPopup()
        except Exception:
            log.exception("NVDA Cleaner could not open its report dialog")
            if self._active:
                ui.message(tr("Nie udało się otworzyć raportu NVDA Cleaner."))
        finally:
            self._dialog = None
            operation.answer(accepted and self._active, selected_locations=selected)

    def _show_completion(self, operation: Operation, result: dict) -> None:
        save_report = False
        save_log = False
        frame = gui.mainFrame
        try:
            if not self._active or self._operation is not operation:
                return
            frame.prePopup()
            try:
                if operation.reporting.show_summary and result["ReportAvailable"]:
                    self._dialog = CleanupSummaryDialog(frame, result["Summary"], result["CanSaveReport"],
                                                        result["ReportStatus"])
                    with self._dialog as dialog:
                        save_report = dialog.ShowModal() == wx.ID_SAVE and result["CanSaveReport"]
                    self._dialog = None
                    operation.presented_result = True
                if self._active and operation.reporting.ask_to_save and result["CanSaveReport"] and not save_report:
                    save_report = self._ask_to_save(frame, operation, result, issue_log=False)
                if self._active and result["CanSaveLog"]:
                    save_log = self._ask_to_save(frame, operation, result, issue_log=True)
            finally:
                frame.postPopup()
        except Exception:
            log.exception("NVDA Cleaner could not open the completion dialog")
            if self._active:
                ui.message(tr("Nie udało się otworzyć podsumowania NVDA Cleaner."))
        finally:
            self._dialog = None
            operation.answer(save_report and self._active, save_log=save_log and self._active)

    def _ask_to_save(self, frame, operation, result, issue_log):
        if issue_log:
            prompt = tr("Czy zapisać uwagi w dzienniku błędów w Dokumentach?")
            status = result["NotesStatus"]
        else:
            prompt = tr("Czy zapisać raport z czyszczenia w Dokumentach?")
            status = result["ReportStatus"]
        if not operation.presented_result:
            prompt = result["Summary"] + "\n\n" + prompt
        self._dialog = CleanupSummaryDialog(frame, prompt, can_save=True, status=status, ask=True, issue_log=issue_log)
        with self._dialog as dialog:
            accepted = dialog.ShowModal() == wx.ID_SAVE
        self._dialog = None
        operation.presented_result = True
        return accepted

    def _on_finished(self, operation: Operation, result: dict | None, error: Exception | None) -> None:
        if not self._active or self._operation is not operation:
            return
        self._operation = None
        if error is not None:
            log.error("NVDA Cleaner engine failed: %s", error)
            if operation.mode != "automatic" or not self._error_reported:
                ui.message(tr("Błąd NVDA Cleaner. Szczegóły są w dzienniku NVDA."))
            self._error_reported = True
        elif result is not None:
            self._error_reported = False
            self._last_notes = result["Notes"]
            messages = []
            if result["Issues"]:
                log.warning("NVDA Cleaner %s cleanup:\n%s", operation.mode, self._last_notes)
            if operation.mode in ("automatic", "quick"):
                if not operation.presented_result:
                    messages.append(result["Summary"])
            elif not operation.presented_result:
                messages.append(" ".join(line for line in result["Speech"].splitlines() if line))
            if self._last_notes:
                messages.append(tr("Szczegóły są w ustawieniach NVDA Cleaner, Ostatnie uwagi."))
                if result["NotesStatus"]:
                    messages.append(result["NotesStatus"])
            if result["ReportStatus"]:
                messages.append(result["ReportStatus"])
            if messages:
                ui.message(" ".join(messages))
        self._offer_pending_update()
        self._arm()
