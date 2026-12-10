# Audio credits

All engine sounds are from [Freesound](https://freesound.org) and released under
**Creative Commons 0** (public domain), so they can ship in a commercial Steam game with no
attribution required. We credit them anyway.

| File | Source | Author | License | Used |
|---|---|---|---|---|
| `audio/engine_bike_idle.ogg` | [Single Cylinder Motorcycle](https://freesound.org/s/361407/) (#361407) | richwise | CC0 | idle, 8.6–14.6 s |
| `audio/engine_bike_rev.ogg` | [Single Cylinder Motorcycle](https://freesound.org/s/361407/) (#361407) | richwise | CC0 | revving, 19.7–22.0 s |
| `audio/engine_excavator.ogg` | [Diesel idle 1](https://freesound.org/s/565598/) (#565598) | C-V | CC0 | 10.0–18.0 s |
| `audio/engine_dozer.ogg` | [Bulldozer Encendida](https://freesound.org/s/850572/) (#850572) | Mariayolanda511 | CC0 | 18.0–25.5 s |

Also considered (CC0, not used yet): [Truck Engine Idle Loops](https://freesound.org/s/187564/)
by qubodup (construction-site vehicle idles), [Excavator 4](https://freesound.org/s/606943/)
by eZZin, [Motocross bike starting and ticking over](https://freesound.org/s/175964/) by
kristian321, and [single_cylinder_moto_engine.wav](https://freesound.org/s/517597/) by lartti.

## How the loops were made

Each loop is a steady stretch of the recording, mono, DC removed, with the last 0.3–0.5 s
crossfaded (equal power) into the start so it repeats without a click, then normalised to about
−18 dBFS RMS (−16 for the rev loop) and encoded as Ogg Vorbis q6. The import settings loop them.

The engine code pitches each loop by how fast the engine is turning compared to the speed it
was recorded at. The bike's idle loop fires at about 18 Hz (≈2200 rpm for a four-stroke single)
and the rev loop at about 42 Hz (≈5000 rpm). Those are the `audio.bike_idle_rpm` and
`audio.bike_rev_rpm` cvars.

## Before release

These loops were cut from Freesound's high-quality MP3/OGG **previews**, which anyone can fetch
without logging in. Before shipping, download the original WAV/FLAC files (this needs a free
Freesound account) and recut the loops from them for the best quality. Then keep this table up
to date.
