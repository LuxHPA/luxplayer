// SPDX-FileCopyrightText: 2026 Simone Filippini <info@simonefilippini.it>
// SPDX-License-Identifier: GPL-3.0-or-later

using LuxHPA.Output;
using LuxHPA.Player;
using LuxHPA.Player.App;
using LuxHPA.Player.Cli;

// Command-line entry point: parses the arguments and runs the chosen action. A failure prints
// "luxplayer: <error>" on stderr and exits with 1.
try
{
    switch (Options.Parse(args))
    {
        case CliAction.Help:
            Console.Out.Write(Usage.Text());
            break;
        case CliAction.Version:
            Console.Out.Write(
                $"luxplayer {Usage.Version}\n\n" +
                "This program is free software: you can redistribute it and/or modify\n" +
                "it under the terms of the GNU General Public License as published by\n" +
                "the Free Software Foundation, either version 3 of the License, or\n" +
                "(at your option) any later version.\n\n" +
                "This program is distributed in the hope that it will be useful,\n" +
                "but WITHOUT ANY WARRANTY; without even the implied warranty of\n" +
                "MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the\n" +
                "GNU General Public License for more details.\n\n" +
                "You should have received a copy of the GNU General Public License\n" +
                "along with this program.  If not, see <https://www.gnu.org/licenses/>.\n");
            break;
        case CliAction.ListDevices:
            Actions.ListDevices();
            break;
        case CliAction.ListMixers listMixers:
            Actions.ListMixers(listMixers.Config);
            break;
        case CliAction.Run run:
            Runner.Run(run.Config);
            break;
    }
    return 0;
}
catch (Exception e)
{
    if (!(e is PlayerException || e is OutputException))
        throw;
    Console.Error.Write($"luxplayer: {e.Message}\n");
    return 1;
}
