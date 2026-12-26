# Personal TV

A plugin for Jellyfin 12.4: live TV, films, shows and catch-up from Xtream providers, with a login for each person.

**This is a beta.** It is tested on a real Jellyfin, but so far only with pretend providers, and real ones differ. Make a
backup of your server first. It is a hobby project, so answers can take a while.

- Each login belongs to the people who may watch with it. Everyone else does not see what is in it, on no page and
  in no app, because Jellyfin itself hides it.
- An administrator enters logins and chooses who may watch. People may also enter one of their own, in apps that have
  a page for it, unless that is turned off.
- Jellyfin does the rest as with any tuner: the guide, recording, and changing the picture for players that need it.
- Films and shows become ordinary libraries, one of each for a login, so they have posters, seasons, "continue watching"
  and a place in the search. An administrator chooses which groups. New titles arrive every night.
- "Catch-Up TV" is a folder with the programmes that were already on, by channel and day, if the provider keeps them.
- However many people watch a channel, the provider sees one connection. Nobody but the server learns the password.
- A channel starts quickly. The plugin sees by itself what is in it, so Jellyfin does not have to wait and look, and
  whoever begins to watch gets the last seconds at once.
- Films take a connection only while the next part is read, so one login is often enough for a film and its preview
  pictures. The plugin never opens more connections than the provider allows.

## Getting it

In Jellyfin 12.4, add this address under Dashboard → Plugins → Manage Repositories.

    https://raw.githubusercontent.com/Rizavur/jellyfin-plugin-personal-tv/main/dist/manifest.json

Then install "Personal TV", restart the server, and open the plugin's settings to add a login.

Use it only with services that you may lawfully watch.

## What to know

- Recordings and planned recordings are shared by everybody who may see recordings. Jellyfin has no owner for them.
- Whoever may manage the server can see that every login exists, and may change it.
- A film always comes through the server, never straight from the provider. So the server needs the bandwidth for it.
- Films and shows are small files with a link in `data/personal-tv/library`. The plugin keeps that folder, so what is
  changed in it is undone.
- Descriptions and posters come from the usual places if the film is known there, and else from the provider.
- With thousands of shows, the first time takes hours, because the provider is asked about one show after the other.
- Passwords are in `data/personal-tv/logins.json` on the server, which only the server's own account may read. They are
  not encrypted: the server needs them to watch, so a key would have to lie beside them.
- While the guide is updated, a new title can show to everyone in "On now" for less than a second, until it is marked.
- Whoever has the exact number of a title in somebody else's guide can read about it. Jellyfin does not ask there. The
  number cannot be guessed, and nothing can be played that way.

## How it works

| Folder | What it does |
| --- | --- |
| `Logins` | Keeps the logins, and does everything that has to follow when one changes |
| `Access` | Hides each login from everyone who may not watch, with tags that Jellyfin's accounts block |
| `Xtream` | Talks to the provider |
| `Tuner` | Shows each login to Jellyfin as a tuner, and carries a channel to everyone who watches |
| `Guide` | Reads the provider's guide |
| `Library` | Makes the libraries for films and shows, and says what the provider knows about them |
| `Files` | Carries a film from the provider to the player, piece by piece |
| `CatchUp` | Shows programmes that were already on |
| `Api` | What apps can talk to, under `/PersonalTv` |
| `Pages` | The settings in Jellyfin's dashboard |

## Building

    dotnet test tests/PersonalTv.Tests
    dotnet publish src/PersonalTv --configuration Release --output build
    python3 pack.py build https://example.com/where/the/zip/will/be

With a Jellyfin 12.4 at hand, the whole thing can be tried on a real server, with pretend providers and people:

    python3 tests/real-server/check.py <folder with jellyfin.dll> build
    python3 tests/real-server/page.py <folder with jellyfin.dll> build <folder with Jellyfin's built web page>

The second one clicks through the settings in Jellyfin's real web page.

The last line of the first block makes a zip and a `manifest.json`. The address of that manifest is what goes into Jellyfin under
Plugins → Repositories.

## Licence

GPL-3.0, because it is made to run inside Jellyfin. Not affiliated with Jellyfin or with any provider. It comes without
any channels.
