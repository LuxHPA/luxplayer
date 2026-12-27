# LuxPlayer

The network audio player of [Lux High Precision Audio](https://luxhpa.github.io). It connects to a LuxDSP server and
plays the PCM or DSD stream the server sends, bit-perfect, on a local audio device.

To download, install and use Lux, see [luxhpa.github.io](https://luxhpa.github.io). The options
of `luxplayer` are in its manual page, [docs/luxplayer.1](docs/luxplayer.1)
([PDF](docs/luxplayer.pdf)).

## Build

`LuxHPA.Player` references `luxoutput`, the native audio output, and `luxprotocol`, the protocol
between LuxDSP and its players, by relative path, so the three repositories are cloned side by
side. The build needs the .NET 10 SDK and Rust with `cargo`; on Linux also a C compiler and the
alsa-lib headers.

```sh
for repo in luxplayer luxoutput luxprotocol; do git clone https://github.com/LuxHPA/$repo.git; done
dotnet build luxplayer/LuxPlayer.slnx -c Release
dotnet test luxplayer/LuxPlayer.slnx
```

The scripts of `deploy` build the archives and the packages of a release with those of `luxdesign/packaging`, so they
need `luxdesign` cloned next to the three. `luxdesign/packaging/manual.sh luxplayer luxplayer.1` renders the manual page
into the PDF; it needs groff and Ghostscript.

## License

GPL-3.0-or-later, see [LICENSE](LICENSE). The Windows archive of a release also carries the
license of the Steinberg ASIO SDK, with which its output library is built.
