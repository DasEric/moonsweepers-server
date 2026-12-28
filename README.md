# Moon Sweepers – Dedicated Servers

An unofficial mod for [Moon Sweepers](https://store.steampowered.com/app/5335510/) that adds real dedicated servers: the world keeps its own home, nobody has to host, and everyone joins with an address.

* Own server list in the game, direct connect, password protection
* Bring your own world to the server
* Up to 15 players; the server itself takes no slot
* In all languages of the game

**[Download the latest version](https://github.com/DasEric/moonsweepers-server/releases/latest)**

## Join a server

Every player needs the mod. Download **MoonSweepers-Mod-Setup.exe**, close the game, run it and click *Install*. Windows may warn about an unknown publisher: *More info* → *Run anyway*.

**1.** Start the game and open **Join game**.

![Main menu](docs/join-game.png)

**2.** Choose **Dedicated servers**, then **Add server**. Servers you add stay in this list. *Direct connect* joins right away.

![Server list](docs/servers.png)

**3.** Enter the address you got from the server's owner, and the password if there is one. Then select the server and click **Join**. After the first time, the game remembers the password.

![Add server](docs/add-server.png)

New versions are announced in this list, and one click updates the mod and restarts the game. **You can only join a server that has exactly the same version of the mod.**

## Run a server

Friends on the internet can only join if port **27420 (TCP and UDP)** is forwarded in your router. All settings are explained in `server.cfg`, which is created by the first start.

### Windows

1. Put **MoonServer.exe** into a folder of its own, for example `C:\MoonServer`.
2. Run it. It makes its own copy of your installed game (about 2 GB) and asks for a name and a password.
3. Type `stop` to save and quit.

You can keep playing on the same PC: join with `127.0.0.1`.

**Updates:** `MoonServer.exe` updates itself. It looks for a new version when it starts, and every 30 minutes while it is running. A running server only updates while nobody is online; it saves the world first and is back after about a minute. To turn this off, set `auto_update = no` in `server.cfg`.

### Docker

Needs 6 GB of memory (8 GB for a big world) and 8 GB of disk space. The game is downloaded with a Steam account that owns it. Download [compose.yml](compose.yml), enter your Steam account name, then:

```sh
docker compose run --rm server login
docker compose up -d
```

`login` asks for your Steam password and Steam Guard code. The settings are in `compose.yml`; everything else is kept in the Docker volume `moonserver`.

### Pterodactyl

Import [egg-moonsweepers.json](pterodactyl/egg-moonsweepers.json) and create a server with at least 6 GB of memory, better 8 GB for a big world. Enter your Steam account name; the first start asks for the password in the console and, if you use it, for Steam Guard. After that you stay signed in. If you don't want that, upload your game folder as `game`.

### Bring your own world

1. In the game (with the mod installed): **Play**, select the world, **Export for server**. The folder `Documents\Moon Sweepers Export` opens with a zip.
2. Put the zip into the server's folder `import`. Don't unpack it.
   * Windows: the folder is next to `MoonServer.exe`.
   * Pterodactyl: upload it under *Files* → `import`.
   * Docker: `docker compose cp MyWorld.zip server:/home/container/import/`
3. Restart the server. The console says `World "..." imported`, and the server runs this world from now on. You don't have to change the world name in the settings.

Your tools, money and vehicles stay yours if you join with the same Steam account. The world on your PC is not changed; from then on the two are separate. Backups in `backups` can be restored the same way.

### Other mods

The server calculates the world, so mods that add buildings or machines have to run there too. Put their files (whatever belongs into `BepInEx/plugins`) into the server's folder `mods` and restart it. They stay there when the server updates. Every player needs the same mods. Don't remove such a mod later: what was built with it would turn into something else.

### Commands

`help` lists all of them. The most important ones: `status`, `players`, `say`, `save`, `backup`, `kick`, `ban`, `stop`.

Is the server slow or does it use a lot of memory? Type `debug`, play for a while and type `debug` again. The file `logs/debug-….log` then shows where the load comes from. It also lists who built, moved or removed what and where, and why the server refused something. Please attach it when you open an issue.

## Good to know

* The server and all players need the same version of the game and of the mod. After a game update, the mod may need an update too.
* The connection is not encrypted. Don't use a password that you use elsewhere.
* No game files are included.

## License

© 2026 [DasEric](https://github.com/DasEric). You may use, change and share this mod for free. **Every fork and every modified version must keep the [license](LICENSE) and credit DasEric in its README:**

```text
Based on "Moon Sweepers - Dedicated Servers" by DasEric
https://github.com/DasEric/moonsweepers-server
```

Parts made by others have their own licenses, see [licenses](licenses/THIRD-PARTY.txt).
