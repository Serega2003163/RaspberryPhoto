#!/usr/bin/env bash
set -e

DIR="$(cd "$(dirname "$0")" && pwd)"

# 1) заставляем грузить нативные библиотеки рядом с приложением
export LD_LIBRARY_PATH="$DIR:$LD_LIBRARY_PATH"

# 2) принудительно подсовываем freetype с нужным символом FT_Get_BDF_Property
export LD_PRELOAD="$DIR/libfreetype.so.6"

# 3) старт приложения
exec "$DIR/RaspberryPhoto"
