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

## Mitä toimii nyt (v0.1)

- Steam-lobby, kutsut ja liittyminen kaverilistasta
- Tallennuksen siirto, varmuuskopio ja palautus
- Pelaajahahmot (yksinkertainen malli + nimi)
- Ajoneuvot: kuski omistaa auton, muut näkevät interpoloidun liikkeen
- Irtotavarat (`PART`/`ITEM`): poimiminen, heittäminen ja töniminen
- Desync-tarkistus ja automaattinen korjaus
- Kehittäjädumppi FSM:istä (seuraavia vaiheita varten)

## Ei vielä (seuraavat vaiheet)

- Pultit ja osien asennus (FSM-synkka)
- Kaupassa ostaminen / uudet objektit (spawn)
- Moottorin tila, valot, ovet, kellonaika, sää, rahat
- Kunnollinen pelaajamalli ja animaatiot

## Rakentaminen

```
dotnet build -c Release
```

Käännös kopioi `MSCCoop.dll` pelin `Mods`-kansioon. Pelikansion voi vaihtaa: `-p:GameDir="D:\...\My Summer Car"`.

## Testaus (2 pelaajaa)

1. Molemmilla sama modi-versio. WreckMP ei saa olla päällä samaan aikaan.
2. Host: tallenna peli (nuku/tallenna), avaa F8 → **Isännöi peli** → lataa peli → **Kutsu kavereita**.
3. Pelaaja: päävalikossa hyväksy kutsu → modi lataa hostin tallennuksen ja peli käynnistyy.
4. Ongelmatilanteessa lähetä molempien `Mods/Config/Mod Settings/MSCCoop/coop_log.txt`.
