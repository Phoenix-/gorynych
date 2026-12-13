#!/bin/sh
set -eu
root=$1
out=$2
aot=$3
flags='-O2 -fPIC -DSQLITE_THREADSAFE=1 -DSQLITE_DEFAULT_SYNCHRONOUS=2 -DSQLITE_DEFAULT_WAL_SYNCHRONOUS=2'
if [ "$(uname -s)" = Darwin ]; then
  export MACOSX_DEPLOYMENT_TARGET=12.0
  shared=libe_sqlite3.dylib
  shared_flag=-dynamiclib
else
  shared=libe_sqlite3.so
  shared_flag=-shared
fi
cc $flags -c "$root/sqlite3.c" -o "$out/sqlite.o"
if [ "$aot" = true ]; then
  ar rcs "$out/libe_sqlite3.a" "$out/sqlite.o"
else
  cc "$shared_flag" "$out/sqlite.o" -o "$out/$shared"
fi
