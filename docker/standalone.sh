#!/bin/sh
# Puts the downloads for Windows and Linux together, in /downloads. See the stage "standalone" in the Dockerfile.
set -eu
version=$(sed -n 's:.*<Version>\(.*\)</Version>.*:\1:p' /src/Manager.Web/Manager.Web.csproj)
mkdir -p /downloads

# .NET writes the name of the program into the starter, with room for a path. Here it is in the folder "app".
starter() { # <from> <to> <path of the program>
    perl -0777 -e '
        my ($from, $to, $path) = @ARGV; my $name = "Manager.Web.dll";
        open(my $in, "<:raw", $from) or die; my $all = <$in>;
        my $found = () = $all =~ /\Q$name\E\0{64}/g;
        die "the name is there $found times" if $found != 1;
        my $more = length($path) - length($name);
        $all =~ s/\Q$name\E\0{$more}/$path/;
        open(my $out, ">:raw", $to) or die; print $out $all; close $out or die;' "$1" "$2" "$3"
}

assemble() { # <folder> <system>
    mkdir -p "$1/dotnet"
    cp -r /app "$1/app"
    # The Forge only takes a download that has server mods in this folder.
    mkdir -p "$1/SPT_Runtime/user/mods"
    mv "$1/app/save-on-close" "$1/SPT_Runtime/user/mods/spt-server-manager"
    # And client mods only in this one.
    mv "$1/app/server-settings/BepInEx" "$1/BepInEx"
    rmdir "$1/app/server-settings"
    : >"$1/app/standalone" # Tells the program that it is not in a container.
    cp /texts/LICENSE.md /texts/NOTICE.txt "$1/"
}

assemble /win
unzip -q /dotnet/win.zip -d /win/dotnet
starter /starters/win-x64/Manager.Web.exe /win/SPT-Server-Manager.exe 'app\Manager.Web.dll'
cp /texts/README-windows.txt /win/README.txt
sed -i 's/$/\r/' /win/README.txt /win/NOTICE.txt
(cd /win && zip -q -X -r "/downloads/SPT-Server-Manager-$version-win-x64.zip" .)

assemble /linux
tar -xzf /dotnet/linux.tar.gz -C /linux/dotnet
starter /starters/linux-x64/Manager.Web /linux/SPT-Server-Manager app/Manager.Web.dll
cp /texts/README-linux.txt /linux/README.txt
find /linux -type f -exec chmod 0644 {} + && find /linux -type d -exec chmod 0755 {} +
chmod 0755 /linux/SPT-Server-Manager /linux/dotnet/dotnet
tar -czf "/downloads/SPT-Server-Manager-$version-linux-x64.tar.gz" --owner=0 --group=0 --numeric-owner -C /linux .

cd /downloads
for file in SPT-Server-Manager-*; do sha256sum "$file" >"$file.sha256"; done
ls -l
