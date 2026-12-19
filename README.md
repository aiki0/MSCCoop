# MSC Coop (kokeellinen)

Oma moninpelimodi My Summer Cariin (MSCLoader). Ideoita otettu MSCMP:stä (MIT), koodi kirjoitettu alusta.
Sisältää tekoälyn kirjoittamaa koodia (Claude).

## Miten desync estetään

1. **Sama lähtötila:** pelaaja lataa hostin tallennuksen. Pelaajan oma tallennus varmuuskopioidaan ja palautetaan
   automaattisesti session jälkeen (myös kaatumisen jälkeen seuraavalla käynnistyksellä).
2. **Hostin antamat ID:t:** objektit sidotaan hierarkiapolun ja sen jälkeen nimen + lähimmän sijainnin perusteella. ID ei riipu siitä, missä järjestyksessä pelaaja rekisteröi objektit.
3. **Yksi simuloija per objekti:** omistaja simuloi objektia ja muut seuraavat. Host ratkaisee kiistat, ja epoch-numero hylkää vanhentuneet paketit.
4. **Lepoasento luotettavasti:** kun objekti pysähtyy, sen lopullinen asento lähetetään luotettavalla kanavalla.
5. **Tarkistussummat:** host lähettää 2 s välein tarkisteen kaikista levossa olevista objekteista. Jos tarkiste ei täsmää kahdesti peräkkäin, objektit lähetetään uudestaan.
6. **Pelilogiikan tarkisteet:** jokaisen FSM:n auktoriteetti (auton/esineen omistaja, muuten host) lähettää vuorotellen
   tarkisteen asettuneiden FSM:ien arvoista. Jos vastaanottajan kopio poikkeaa kahdesti, se pyytää ko. FSM:n arvot uudelleen.
7. **Jaetut globaalit** (kello, sää ...) lähetetään 2 s välein kokonaan, joten paikallinen muutos ei jää voimaan.
   Rahat ovat hostin, mutta pelaajan omat rahamuutokset (kirjekuoret, lahjapaketin rahat, laskut, ostokset) lähetetään
   hostille erotuksena, ja host lisää ne. Toisen koneen toistamien tapahtumien rahavaikutusta ei lasketa kahdesti.
8. **Uudelleenliittyminen:** liittyjä saa hostin nykytilan (objektit, FSM-arvot, NPC:t), ei pelkkää tallennusta.

## Mitä toimii nyt (v0.6.0)

- Steam-lobby, kutsut ja liittyminen kaverilistasta
- Tallennuksen siirto, varmuuskopio ja palautus
- Pelaajahahmot: pelin oma NPC-ihmismalli (kloonataan pelistä, ei omia assetteja) + nimi,
  kävely- ja istuma-animaatio
- Osien irrotus ja asennus autoon (Removal/Assembly-FSM:t), asennetut osat jätetään pelin hallintaan
- Hostin luomat uudet objektit: jos pelaajan maailma ei tee omaa kopiota 4 s:ssa, se kloonataan
- Kellonaika, sää, rahat ja muut jaetut globaalit, pelaajan aiheuttamat FSM-siirtymät (ovet, napit ...)
- Kaikki irralliset fysiikkaobjektit (myös tagittomat laatikot, puut, roskat)
- AI-liikenne: host ajaa, muut seuraavat (satunnaiset spawnit voivat puuttua toiselta)
- NPC-ihmiset: host lähettää sijainnit ja näkyvyyden
- Toisen ajaman auton moottori (kierrokset, vaihde, kaasu/jarru, ohjaus) ja renkaiden pyöriminen
- Pelilogiikan muuttujat ja vakaat FSM-tilat (öljyt, polttoaine, kuluminen, lämmöt, laitteet ...):
  auton/esineen omistaja on auktoriteetti, muu maailma hostin. Liittyjä saa täyden tilan.
- Pelaajan kävely kosketusalueisiin (TRIGGER ENTER/EXIT) välitetään muille
- Ajoneuvot: kuski omistaa auton, muut näkevät interpoloidun liikkeen
- Kyydissä istuminen (**Y**): jokaisessa autossa on matkustajan paikka (Satsuma, Gifu, Hayosiko, Ferndale,
  Ruscko, traktori lokasuojalla, mopo kuskin takana). Mene lähelle auton matkustajan puolta ja paina Y; Y uudestaan
  poistuu auton viereen. Traktorin kärryn (FLATBED) päällä seisoessa Y:llä pysyt kärryssä kyydissä. Kyydissä oleva
  ei ota autoa omistukseensa, kuski ajaa normaalisti, ja muut näkevät sinut istumassa autossa
- Irtotavarat (`PART`/`ITEM`): poimiminen, heittäminen ja töniminen
- Kädessä pidettävien esineiden käyttö (lahjapaketin avaus, rahojen otto, kirjekuoret, ruoka ...) välitetään muille,
  myös pelaajalta hostille. Peli siirtää kädessä olevan esineen PLAYER-hierarkiaan, joten aiemmin nämä jäivät pois
- Moottorinostin: varren korkeus (pumppaus ylös/alas) välitetään sille, joka ei pumppaa. Koukkujen kosketusalueet,
  pultit ja moottorin kiinnitys seuraavat nostimen omistajan FSM-arvoja (liitoksia rakentavia FSM:iä ei pakoteta
  suoraan tilaan, vaan ne kulkevat samat siirtymät itse)
- Desync-tarkistus ja automaattinen korjaus
- Koko maailman synkka (v0.6): FSM:ien tekstimuuttujat (hinnat, pulttien nimet ...), AI-autojen ja bussin FSM:t
  (ovet, valot, matkustajat), auringon kierto (kaikki kellot näyttävät hostin aikaa). FSM:t, joissa on sekä
  pelaajakohtaisia tiloja (etäisyys, raycast, kosketus) että yhteisiä, synkataan yhteiseltä osaltaan: esim. Unclen
  tarina, talon ovi ja koputus kulkevat hostin mukaan, mutta "onko pelaaja lähellä" pysyy omalla koneella
- Liittyessä poistetaan esineet, joita hostin maailmassa ei enää ole (avattu lahjapaketti, syöty ruoka), ja
  kloonataan hostin uudet esineet heti. Hostilla irti revennyt osa (kolari) irtoaa myös muilla
- Kehittäjädumppi FSM:istä (seuraavia vaiheita varten)
- **Tallenna ja lopeta** (ESC-valikon yläreunassa, myös F8-ikkunassa): hostilla ajaa pelin oman tallennuksen
  (sama kuin vessassa/sängyssä) ja tallentaa jokaisen pelaajan sijainnin, auton/kyytipaikan ja omat tilat
  (nälkä, jano, väsymys, stressi, virtsa, likaisuus, humala, palovammat, allergia) tiedostoon
  `Mods/Config/Mod Settings/MSCCoop/players.json` SteamID:n mukaan. Pelaajat palaavat valikkoon viestillä
  "Host tallensi ja lopetti". Pelaajan napista host tallentaa vain sen pelaajan tilan ja pelaaja poistuu.
  Kun sama pelaaja liittyy uudelleen, hän jatkaa samasta kohdasta (kyytipaikalla tai trailerilla samassa kohdassa,
  kuskin paikalta auton viereen). Tila päivittyy myös tavallisessa poistumisessa ja aikakatkaisussa (viimeisin tieto,
  noin 5 s välein). Rahat ovat edelleen yhteiset (hostin)

## Ei vielä (seuraavat vaiheet)

- Rahamuutos, joka tapahtuu toistetussa FSM-tapahtumassa vasta viiveen jälkeen (Wait-tila), voi laskeutua väärälle koneelle

- Kuolema: pelaaja palaa valikkoon ja voi liittyä uudelleen (ei erillistä respawnia)
- Nukkuessa aika kulkee hostin mukaan (asiakkaan oma aikahyppy korjautuu hostin arvoon)

## Asennus kaverille (tai kaverin Claudelle)

Valmis DLL: lataa `MSCCoop.dll` uusimmasta releasesta (`gh release download -R aiki0/MSCCoop -p MSCCoop.dll`)
ja kopioi se pelin `Mods`-kansioon. Vaatii MSCLoaderin. WreckMP ei saa olla samaan aikaan päällä.

Tai käännä itse: `git clone https://github.com/aiki0/MSCCoop` ja `dotnet build -c Release`
(oletuspolku `C:\Program Files (x86)\Steam\steamapps\common\My Summer Car`, muuten `-p:GameDir="..."`).

## Rakentaminen

```
dotnet build -c Release
```

Käännös kopioi `MSCCoop.dll` pelin `Mods`-kansioon. Pelikansion voi vaihtaa: `-p:GameDir="D:\...\My Summer Car"`.

## Automaattitesti (kehittäjä)

`tools\run-devtest.ps1` käynnistää kaksi pelikopiota (`My Summer Car - Claude1` host, `- Claude2` client)
näkymättömälle Windows-työpöydälle, ajaa ~35 synkkatestiä (esineet, osat, autot, moottori, AI-liikenne, NPC:t,
FSM-arvot, desync-korjaus, asiakkaan ajama auto, kyydissä istuminen ja kärryn päällä seisominen,
uudelleenliittyminen) ja palauttaa 0 vain jos kaikki menevät läpi. `-Visible` näyttää pelit normaalisti.
Skripti käsittelee vain testikopioiden prosesseja, joten tavallinen peli voi olla samaan aikaan auki.

### Maailmavertailu ja interaktiokierros

F8-ikkunassa hostilla on nappi **Vertaa maailmat pelaajan kanssa (kehittäjälle)**: molemmat ottavat kuvan koko
maailmasta (jäykät kappaleet, liikkuvat osat, aktiivisuus, jokaisen FSM:n tila ja muuttujat, jaetut globaalit),
pelaaja lähettää omansa hostille ja host kirjoittaa erot tiedostoon `Mods/Config/Mod Settings/MSCCoop/audit_*.txt`
juurittain ja luokittain. Perustellut poikkeukset (pelaajakohtaiset LOD/etäisyys/raycast-arvot, luurangon luut,
renkaan pyörimiskulma, AI-autojen ajologiikka jne.) listataan omassa osiossaan syineen.
Automaattitesti ajaa vertailun liittymisen jälkeen ja uudestaan "interaktiokierroksen" jälkeen, jossa pelaaja ja
host klikkaavat kumpikin eri puolikkaan maailman interaktioista (`sweep_host.txt`, `sweep_client.txt`).

## Testaus (2 pelaajaa)

1. Molemmilla sama modi-versio. WreckMP ei saa olla päällä samaan aikaan.
2. Host: tallenna peli (nuku/tallenna), avaa F8 → **Isännöi peli** → lataa peli → **Kutsu kavereita**.
3. Pelaaja: päävalikossa hyväksy kutsu → modi lataa hostin tallennuksen ja peli käynnistyy.
4. Ongelmatilanteessa lähetä molempien `Mods/Config/Mod Settings/MSCCoop/coop_log.txt`.
