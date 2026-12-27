# LuxPlayer

The network audio player of [Lux High Precision Audio](https://luxhpa.github.io). It connects to a LuxDSP server and
plays the PCM or DSD stream it receives, bit-perfect, on a local audio device.

For downloads and the user guide, see [luxhpa.github.io](https://luxhpa.github.io). For the options of `luxplayer`, see
its manual page, [docs/luxplayer.1](docs/luxplayer.1) ([PDF](docs/luxplayer.pdf)).

## Build

`LuxHPA.Player` references `luxoutput`, the native audio output, and `luxprotocol`, the protocol between LuxDSP and its
players, by relative path, so clone the three repositories side by side. The build requires the .NET 10 SDK and Rust
with `cargo`. On Linux, it also requires a C compiler and the alsa-lib headers.

```sh
for repo in luxplayer luxoutput luxprotocol; do git clone https://github.com/LuxHPA/$repo.git; done
dotnet build luxplayer/LuxPlayer.slnx -c Release
dotnet test luxplayer/LuxPlayer.slnx
```

The scripts in `deploy` build the release archives and packages. They use the scripts in `luxdesign/packaging`, so clone
`luxdesign` next to the other three. `luxdesign/packaging/manual.sh luxplayer luxplayer.1` renders the manual page as a
PDF. It requires groff and Ghostscript.

## License

GPL-3.0-or-later, see [LICENSE](LICENSE). The Windows release archive also includes the license of the Steinberg ASIO
SDK, which its output library is built with.
