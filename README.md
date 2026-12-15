# Trash cleaner i NVDA Cleaner

Aplikacja Trash cleaner i dodatek NVDA Cleaner porządkują wybrane foldery tymczasowe, pamięci podręczne i własne katalogi w Windows. Korzystają z tego samego silnika czyszczenia i mają polski interfejs. Dodatek ma także angielską wersję językową.

## Którą wersję wybrać?

| Funkcja | Aplikacja Windows | Dodatek NVDA |
| --- | --- | --- |
| Uruchomienie | Osobne okno z raportem po uruchomieniu programu | Skróty dostępne podczas pracy NVDA |
| Czyszczenie ręczne | Przycisk **Usuń zawartość…** i potwierdzenie | **NVDA+Delete** otwiera raport z pytaniem. **NVDA+Shift+Delete** czyści od razu i odczytuje podsumowanie |
| Czyszczenie interaktywne | Przycisk **Czyszczenie interaktywne…** | **Ctrl+NVDA+Delete** |
| Harmonogram | — | Opcjonalnie przy starcie NVDA lub w wybranych odstępach czasu. Domyślnie **Nigdy** |
| Ustawienia | Jedna lista miejsc i jeden próg wieku | Osobne zaznaczenia i progi wieku dla skrótów i automatu |
| Wymagania dla gotowego wydania | Windows x64 i .NET Desktop Runtime 10 x64 | Windows x64, NVDA 2026.1 lub nowsze i .NET Runtime 10 x64 |

## Pobranie i instalacja

Obie paczki są dostępne do pobrania. [Wydania GitHub](https://github.com/Pates2004/nvda-cleaner/releases)

- **Aplikacja Windows.** Rozpakuj `trash-cleaner-windows-x64.zip` i uruchom `Trash cleaner.exe`. Zachowaj wszystkie rozpakowane pliki w jednym folderze.
- **Dodatek NVDA Cleaner.** Otwórz `trashCleaner-<wersja>.nvda-addon`, potwierdź instalację i uruchom ponownie NVDA. Ustawienia i skróty znajdziesz w kategorii **NVDA Cleaner** w ustawieniach NVDA i Zdarzeniach wejścia. [Pomoc po polsku](NvdaAddon/addon/doc/pl/readme.html), [pomoc po angielsku](NvdaAddon/addon/doc/en/readme.html)

W **Sklepie z dodatkami** wybierz **NVDA Cleaner** na liście zainstalowanych dodatków. Akcja **Strona internetowa** otwiera stronę projektu. [Repozytorium projektu](https://github.com/Pates2004/nvda-cleaner)

## Aktualizacje

W obu wersjach użyj przycisku **Sprawdź aktualizacje…** w ustawieniach. Obie wersje sprawdzają najnowsze stabilne wydanie na GitHubie. Pobranie wymaga potwierdzenia, a przed instalacją program sprawdza rozmiar i sumę SHA-256 paczki. Aplikacja uruchamia się ponownie po podmianie plików. Dodatek korzysta z instalatora NVDA i pyta o ponowne uruchomienie czytnika.

W ustawieniach możesz wybrać sprawdzanie co godzinę, co 2–12 godzin, co dzień lub nigdy. Domyślnie obie wersje sprawdzają co godzinę, gdy są uruchomione. NVDA Cleaner sprawdza również przy uruchomieniu NVDA. Gdy dodatek wykryje nową wersję, otwiera okno z opisem zmian i pytaniem o pobranie oraz instalację. Aplikacja Windows powiadamia o nowej wersji, którą możesz zainstalować przez **Sprawdź aktualizacje…**.

Po zmianie nazwy repozytorium przejdź z wersji 1.9.8 lub starszej przez ręczne pobranie aktualnego wydania. Od wersji 1.9.9 oba aktualizatory korzystają ze stałego identyfikatora repozytorium. [Aktualne wydanie](https://github.com/Pates2004/nvda-cleaner/releases/latest)

Zużyte paczki i pliki robocze trafiają do podfolderu `work\Trash\Trash\Aktualizacje` na dysku D, jeśli jest tam `work\Trash`. W przeciwnym razie używany jest dysk systemowy.

## Miejsca i reguły czyszczenia

- **`C:\work\Trash` i `D:\work\Trash`.** Są osobnymi pozycjami i domyślnie są odznaczone. Czyszczą zawartość bezpośrednich podfolderów. Przykładowo usuwają `D:\work\Trash\mama\stary.txt`, zachowując `D:\work\Trash\mama` oraz pliki leżące bezpośrednio w `D:\work\Trash`. Katalog na innym dysku możesz dodać jako własny.
- **Temp i pamięci podręczne.** Każda pozycja pokazuje konkretną ścieżkę. Fabrycznie zaznaczone są standardowe miejsca Windows, w tym Temp użytkownika i systemu, `TempState` aplikacji pakietowych i pobrane pakiety Windows Update. Opcje takie jak `C:\Temp` oraz rozpoznane pamięci Unigrama, Kodeksika, Firefoksa, Chrome, Edge, Opery, Opery GX, Thunderbirda, Brave, Vivaldiego, Steam, Discorda i NuGet można włączyć osobno. Domyślne czyszczenie ręczne działa **bez progu wieku**, a czyszczenie automatyczne NVDA ma próg **7 dni**. Aktywne aplikacje lub usługi mogą wstrzymać część czyszczenia.
- **Własne foldery.** W ustawieniach wybierz **Dodaj folder…**. **Cała zawartość** obejmuje pliki i wszystkie podfoldery w środku. **Tylko zawartość podfolderów** działa tak jak opcja `work\Trash`. Oba tryby zachowują sam wybrany folder. Własne foldery i `work\Trash` są czyszczone bez progu wieku.

Na liście użyj strzałek i spacji, aby zmienić zaznaczenie. Delete usuwa wskazaną pozycję z ustawień. **Usuń wszystkie** opróżnia listę, a **Przywróć fabryczne** odtwarza listę i domyślne zaznaczenia. W NVDA obie listy dzielą pozycje, a ich zaznaczenia są niezależne. Nowy własny folder jest zaznaczony dla skrótów.

W **Wyjątkach…** wybierz **Dodaj wyjątek…**. Wpisz ścieżkę lub użyj **Przeglądaj…**, aby wskazać plik albo folder. Przykładowo dodaj `C:\krowa\krowa.txt` i `C:\krowa\wielka krowa`, żeby zachować plik oraz cały podfolder podczas czyszczenia `C:\krowa`. Wyjątki obowiązują przy czyszczeniu ręcznym i automatycznym.

W oknach dodawania własnego folderu i wyjątku możesz opcjonalnie wpisać **Opis**. Lista wyświetla go przed ścieżką. Opis istniejącego wpisu zmienisz przez **Edytuj folder…** lub **Edytuj wyjątek…**.

Włącz **Ponawiaj ręczne usuwanie własnych plików z blokadą NTFS**, jeśli plik ma jawny zakaz usuwania dla Twojego konta. Opcja działa po potwierdzeniu czyszczenia (w NVDA przez **NVDA+Delete**) w `work\Trash` i we własnych folderach. Program na czas otwarcia pliku cofa konkretną odmowę i przywraca uprawnienia przed usunięciem. Naprawa obejmuje zwykłe pliki należące do Ciebie z jednym dowiązaniem twardym.

Czyszczenie usuwa dane trwale. **Usuwaj osierocone dowiązania katalogowe** jest domyślnie włączone dla czyszczonej zawartości koszy roboczych i własnych folderów. Program usuwa wpis dowiązania NTFS do nieistniejącego katalogu na dostępnym dysku lokalnym, po czym może usunąć opróżniony podfolder. Brakujące lokalizacje, działające dowiązania i pozostałe punkty ponownej analizy są pomijane. Jeśli plan jest pusty, program wyświetla „Brak rzeczy do usunięcia”.

Przed doliczeniem elementu do pozycji **Do usunięcia** program sprawdza dostęp potrzebny do jego usunięcia. Blokady i brak uprawnień pojawiają się w uwagach ze skanowania. Po zwolnieniu blokady ponowny podgląd może uwzględnić plik.

## Czyszczenie interaktywne

Uruchom **Czyszczenie interaktywne…** w aplikacji lub naciśnij **Ctrl+NVDA+Delete** w NVDA. Program sprawdza dostępne miejsca z katalogu i własne foldery, uwzględniając wyjątki i próg wieku ustawień ręcznych. Lista pokazuje opisy, ścieżki i rozmiar danych do usunięcia. Wszystkie miejsca z danymi do usunięcia są początkowo zaznaczone. Użyj spacji lub przycisków **Zaznacz wszystkie** i **Odznacz wszystkie**, a następnie wybierz **Usuń wybrane**. Program zachowuje odznaczone miejsca i stosuje dotychczasowe ustawienia raportu i dziennika.

## Podsumowanie i pliki raportów

W **Ustawieniach** aplikacji Windows i dodatku NVDA możesz włączyć poniższe opcje. Domyślnie są odznaczone.

- **Uwzględniaj zachowane foldery pierwszego poziomu w raporcie** dolicza bezpośrednie podfoldery w podglądzie skanowania dla `work\Trash` i własnych wpisów w trybie **Tylko zawartość podfolderów**.
- **Pokaż podsumowanie po czyszczeniu** otwiera okno z liczbą usuniętych plików i folderów oraz szacunkową ilością odzyskanego miejsca na dysku. Okno ma przyciski **OK** i **Zapisz raport**.
- **Zapisuj raport automatycznie** tworzy plik w folderze Dokumenty po zakończeniu czyszczenia.
- **Pytaj o zapisanie raportu po czyszczeniu** wyświetla pytanie, jeśli raport z tego czyszczenia jeszcze nie został zapisany.

Raport, np. `cleanupreport-2026-12-13_16-20-05.txt`, zawiera podsumowanie, listę trwale usuniętych plików i folderów oraz uwagi z operacji.

W NVDA te opcje dotyczą czyszczenia z obu skrótów i zaplanowanych cykli. Gdy okno wyniku jest wyłączone, NVDA dalej odczytuje wyniki oraz informuje o zapisie raportu.

Przez przycisk **Ostatnie uwagi…** w ustawieniach aplikacji i dodatku możesz odczytać szczegóły ostatniego czyszczenia w bieżącej sesji. Opcja **Zapisuj dziennik błędów w Dokumentach** jest domyślnie zaznaczona. Jeżeli wystąpią uwagi, oba programy dopisują szczegóły do pliku `Trashcleanererror.log`. Pozycja **Otwórz dziennik czyszczenia** otwiera plik w Notatniku. Domyślnie odznaczone pole **Pytaj o zapisanie dziennika błędów po czyszczeniu** pozwala potwierdzić zapis, gdy pojawiły się uwagi i dziennik nie został jeszcze zapisany. Aby zapisywać tylko po potwierdzeniu, odznacz automatyczny zapis dziennika.

Na listach czyszczenia dostępne są osobne ścieżki cache shaderów Chrome i Edge, w tym cache Dawn z profili przeglądarek i znane katalogi `GPUPersistentCache`. Są domyślnie odznaczone i czyszczone po zamknięciu odpowiedniej przeglądarki.

Firefox i Thunderbird mają osobne wpisy dla katalogów `cache2\entries` i `cache2\doomed` oraz plików indeksu cache. Wykrywane są profile instalatora, Sklepu Microsoft i prawidłowe profile zapisane w `profiles.ini`. Przed czyszczeniem zamknij odpowiedni program.

## Podziękowania

Updater provided by Proszczok (AudioHebel approach). Przebieg aktualizacji NVDA Cleaner wzorowano na AudioHeblu. [AudioHebel](https://github.com/proszczok2002/AudioHebel)

## Kompilacja ze źródeł

Użyj Windows x64 i .NET SDK 10. Do spakowania dodatku potrzebny jest również Python 3. Uruchom w PowerShellu z katalogu repozytorium.

```powershell
$buildDir = Join-Path $env:TEMP 'TrashCleanerBuild'
dotnet build .\TrashCleaner.csproj -c Release -o .\Installfiles --artifacts-path (Join-Path $buildDir 'Desktop') -p:DebugType=none
python .\NvdaAddon\build.py (Join-Path $buildDir 'NvdaAddon')
```

Wyniki znajdziesz w `Installfiles`. Projekt Windows Forms znajduje się w katalogu głównym. `NvdaAddon` zawiera interfejs dodatku, harmonogram, skrypt pakujący i projekt procesu pomocniczego. Proces pomocniczy kompiluje te same źródła odpowiedzialne za skanowanie, czyszczenie i raporty.
