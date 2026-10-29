FROM node:22-bookworm-slim AS node

FROM mcr.microsoft.com/dotnet/sdk:10.0
COPY --from=node /usr/local/ /usr/local/
WORKDIR /workspace/src/WeatherApp.Client
COPY src/WeatherApp.Client/package.json ./
COPY src/WeatherApp.Client/.config/dotnet-tools.json ./.config/dotnet-tools.json
RUN dotnet tool restore && npm install

EXPOSE 5173
