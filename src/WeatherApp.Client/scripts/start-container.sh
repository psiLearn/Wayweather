#!/bin/sh
set -eu

exec dotnet fable watch src --run vite
