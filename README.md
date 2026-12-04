# YunYunConverter

Converts 4K osu!mania beatmaps into [YunYunLoader](https://github.com/EBro912/YunYunLoader) songs for *Yunyun Syndrome!? Rhythm Psychosis*

# Setup

## Windows
The dotnet 10 runtime is required, download it from https://dotnet.microsoft.com/en-us/download/dotnet/10.0/runtime

## Linux 
First run `chmod +x ./yunyunconv` to make it executable

You may have to install a package called dotnet-runtime-10.0 or something similar. It should work on any distro that supports dotnet 10.0. I haven't tested the path detection, so make sure it is correct (visible in `--help`) and change it with `--set-path` if it is not

# Usage

```powershell
yunyunconv.exe "https://osu.ppy.sh/beatmapsets/2273820"
```

The input can be an `osu.ppy.sh` or `beatconnect.io` URL, a beatmapset ID, a local `.osz`/`.zip` file or an unpacked beatmap folder.

| Option | Description |
|---|---|
| `-o, --output <dir>` | Output folder. Defaults to the game's `Songs` folder in your Steam libraries on Windows or Linux, or the current folder if the game isn't found. |
| `--zip` | Write a `.zip` instead of a folder. |
| `-d, --diffs <list>` | Difficulty numbers to convert, such as `1,2,4`. |
| `--id <songId>` | Override the `ID` in `song.json`. |
| `-h, --help` | Show help. |

If the `Songs` folder is found wrongly, save the right one so every later run uses it:

```powershell
yunyunconv.exe --set-path "D:\Games\Yunyun_Syndrome\Songs"
```

# Issues
Please create an issue if something doesn't work, especially if using on Linux. Explain what you were trying to do, what you expected, and what OS / Distribution you are on.