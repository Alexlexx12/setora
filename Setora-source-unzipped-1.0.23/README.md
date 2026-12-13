# Setora — PA4X Set Manager

Sursa WinForms pentru Windows este inclusă în această arhivă, împreună cu `PA-Manager-Reference.png`, captura care definește aspectul urmărit. Arhiva este proiect sursă, nu installer.

Aplicație desktop Windows nativă, realizată cu .NET 8 WinForms. Interfața nu folosește browserul.

## Funcțional în această versiune

- Deschide folderul unui set `.SET` sau arhiva ZIP a setului.
- Citește băncile `SOUND/*.PCG`, afișează intrările cu nume și atașează fiecărui ton în memorie intrarea din index, blocul OC31/OC32 original și parametrii decomprimați atunci când recordul este suportat.
- Verifică mărimea și checksum-ul XOR al blocurilor OC31/OC32 la încărcare.
- Arată două seturi alăturate.
- Permite tragerea unei singure intrări în pagina selectată P1–P6 din celălalt panou.
- Paginile goale sunt roșii; paginile cu intrări adăugate sunt verzi.
- Pune tonul tras în coada de merge și îl adaugă la sfârșitul băncii PCG selectate când salvezi.
- Poate reda note MIDI printr-un port MIDI OUT Windows către PA4X.

Pentru audiție autentică, conectează PA4X la PC prin USB MIDI, alege ieșirea MIDI a clapei și încarcă pe PA4X setul sursă. Setora selectează banca USER și trimite notele de pe claviatura virtuală prin motorul de sunet al clapei. Programul nu sintetizează sunetele Pa4X pe PC.

## Merge `.SET`

- Butonul **MERGE SET** copiază setul destinație într-un folder nou și adaugă fiecare ton ales la banca PCG selectată.
- Writer-ul adaugă intrarea KORF și blocul OC31/OC32 original, actualizează lungimile, tabelul de offseturi KBEG și contorul KEND, apoi recitește fișierul rezultat și verifică tonurile vechi și cel adăugat.
- Ca să păstreze sample-urile, merge-ul între seturi diferite continuă doar când `MULTISMP/RAM.KMP` și toate fișierele `PCM/*.PCM` sunt identice. Dacă diferă, operația se oprește înainte să scrie, fiindcă remaparea identificatorilor multisample/sample nu este încă implementată.
- Setul original nu este modificat. Ieșirea este un folder `*-Merged.SET`.

## Compilare în Windows

Deschide `Setora.Native.csproj` în Visual Studio 2022 cu suportul .NET 8, apoi folosește **Build** sau **Publish** din interfața Visual Studio. Proiectul țintește `net8.0-windows` și WinForms.

## Deschiderea unei arhive cu mai multe seturi

Dacă un ZIP conține mai multe directoare `.SET`, Setora afișează o listă și poți alege setul care se încarcă în panoul curent. Astfel, arhiva poate fi deschisă de două ori pentru a compara seturile din ea.

## Limită la transferul între seturi

Tonurile din seturi diferite pot fi transferate numai dacă `MULTISMP/RAM.KMP` și fișierele `PCM/*.PCM` sunt identice. Dacă sample-urile diferă, Setora oprește operația pentru a evita un rezultat cu sunet greșit. Remaparea sample-urilor între seturi nu este implementată.


