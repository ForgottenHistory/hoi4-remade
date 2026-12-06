# Save and load

A game saved from the escape menu and loaded later, in the same session or a new one, carries on as if it had never
stopped: a war played on after a load is byte for byte the same as the one that kept running. The windows are
HOI4's: Save Game and Load Game from `interface/ingamemenu.gui` (`ingamemenu_save`, `ingamemenu_load`,
`savegame_item`), Delete through the confirmation popup. Files are `.hoi4`; the header carries the player's tag and
the game date for the lists.

## How it works

- **Engine:** `SaveManager` saves its own systems (time, provinces, countries, units and their movement,
  characters, modifiers, resources, diplomacy and the registered GameSystems) with atomic writes, and a header that
  reads without the payload. The game adds **named sections** (`RegisterSection(name, version, save, load)`), each
  its own `BinaryWriter` / `BinaryReader`, so a section that changes or is missing doesn't break the others.
- **Game:** `Hoi4Saves.Register(name, version, save, load, missing)` adds a system's section (list them with
  `grep -rn 'Hoi4Saves.Register("' Assets/Game`). `Save` writes only the system's authoritative state. `Load`
  **replaces** everything it holds (clear, then read), with `version` being the one the section was written with.
  `missing` runs instead for a save older than the section, so the system resets rather than keep the last game's
  state. `Hoi4Saves.Loaded` fires once every section is in: drop derived caches and rebuild them there.
- **When:** saves and loads happen between hours, never inside a tick. A load pauses the game. The clock is held
  (`TimeManager.AddHold`, `Hoi4Simulation.Loading`) until the content has loaded, so the start's variables and
  effects land on the first day.
- **Not allowed:** saving while a peace conference is open (Save is greyed out, because the picks live in its
  window).

## A new system's section

- **Ids.** Country, province, unit, character and HOI4 state ids are stable across a save. Anything indexed into
  data loaded from files (technologies, focuses, decisions, events, ideas, equipment archetypes) is written as its
  **string id**, so a save survives a converter run that reorders the data.
- **Counters and days.** Save every next-id counter, and any day count the system keeps itself (or move it to the
  tick).
- **What to save.** Saved: authoritative state, and the AI's memory (battle plan AI states, army AI plans,
  diplomacy AI strategies), so it doesn't re-plan from scratch after a load. Not saved: presentation (meshes,
  drawings, arrows, sky), UI drafts, and caches that can be rebuilt the same from saved state.
- **Key order.** Write every keyed collection in key order (`Hoi4SaveIO`: `WriteIds`, `WriteSet`, `WriteMap`,
  `InKeyOrder`; ordinal for strings). A Dictionary's or HashSet's own order follows its insert and remove history,
  and the same state must write the same bytes.
- **Fixed point** raw (`WriteFP`), strings never null (`WriteNullable` where null means something).
- **Bump the version** when the layout changes, and read the old layout (or reset through `missing`).

## Rules for the simulation

A loaded game only plays on the same if the running game holds nothing at a save point that the loaded one
doesn't. Every system that runs in the tick keeps to these:

- **Walk in a canonical order.** A running game and the same game loaded hold equal hash collections in different
  orders. A walk whose order decides anything (who acts first, who takes the last slot, which tie wins) sorts what
  it reads. A walk that only sums or checks membership can stay as it is. The engine's list queries already come in
  id order: units in a province or of a country, moving units and arrivals, a country's provinces, enemies, wars,
  allies, guarantees and the opinion lists.
- **End caches where a save can fall.** A cache built during an hour is cleared when the hour ends
  (`Hoi4BattlePlans.EndHour`) or keyed by the tick. A cache kept longer is either rebuilt the same from saved state
  or saved itself. A "once a day, on first ask" cache must be saved, since its first ask came before the save:
  encirclement's reach and the day's sea supply routes are saved.
- **Use synchronous hooks, not queued events.** EventBus events reach handlers once a frame, a varying number of
  hours late. Simulation follows `ProvinceSystem.OwnerChanged` / `ControllerChanged` and `UnitSystem.Destroyed` /
  `OwnerChanged` (unsubscribe with `Hoi4Unhook`), and leaves the events to views.

Background: engine logs `Docs/Log/2026/12/06/1-diplomacy-in-saves.md` and `2-canonical-order-and-sync-hooks.md`.

## Checking it

Bridge commands: `save NAME`, `load NAME`, `savecheck` and `savecompare A B`.

- **`savecheck`** saves, loads at once, saves again and compares the two files section by section. A section that
  differs lost or changed something on the way. It can't see state that is never saved.
- **The play-on test** covers that. `save X`, play N days, `save P`; `load X`, play the same N days, `save Q`;
  `savecompare P Q`. First run `load X` twice and compare, to make sure a loaded game plays out the same both times.
  Use a war (`lua @GER c:declare_war_on{target="POL", type="annex_everything"}`), since peace hides most of it.
- **Narrowing a difference.** Compare one-day windows after loads at several days to find where it starts. Then
  save every 2 hours on both sides to find the hour. Then dump the live values of the first differing section in both
  runs (`unity command script eval`). Two values swapped between the runs is a tie broken by order. Something only
  the running game holds is a cache.

Last result (2026-12-06): 63 sections, `savecheck` clean, and a war played 45 days straight through matches the
same war loaded at day 5 and played the other 40.
