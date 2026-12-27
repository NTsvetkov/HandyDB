#!/bin/sh
# Пуска се в контейнер от build-deb.ps1: /work е src/obj/deb, /files е packaging/linux, /project е проектът.
set -eu
root=/tmp/root
install -d "$root/DEBIAN" "$root/usr/lib" "$root/usr/bin" "$root/usr/share/doc/handy-db"
cp -r /work/app "$root/usr/lib/handy-db"
# Само за проследяване с LTTng, а иска библиотека, която я няма в Debian.
rm -f "$root/usr/lib/handy-db/libcoreclrtraceptprovider.so"
# Файловете идват от Windows без права за Linux.
find "$root/usr/lib/handy-db" -type d -exec chmod 755 {} +
find "$root/usr/lib/handy-db" -type f -exec chmod 644 {} +
chmod 755 "$root/usr/lib/handy-db/HandyDb"
ln -s ../lib/handy-db/HandyDb "$root/usr/bin/handy-db"
install -Dm644 /files/handy-db.desktop "$root/usr/share/applications/handy-db.desktop"
install -Dm644 /project/src/yellow-sun-16981.svg "$root/usr/share/icons/hicolor/scalable/apps/handy-db.svg"
install -m644 /project/LICENSE "$root/usr/share/doc/handy-db/copyright"
install -m644 /project/THIRD-PARTY-NOTICES.txt "$root/usr/share/doc/handy-db/THIRD-PARTY-NOTICES.txt"
size=$(du -sk "$root/usr" | cut -f1)
sed -e "s/@VERSION@/$1/" -e "s/@SIZE@/$size/" /files/control > "$root/DEBIAN/control"
sed -i 's/\r$//' "$root/DEBIAN/control" "$root/usr/share/applications/handy-db.desktop"
chmod 644 "$root/DEBIAN/control"
dpkg-deb --root-owner-group -Zxz --build "$root" "/work/handy-db_$1_amd64.deb"
