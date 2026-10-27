FROM node:22-bookworm-slim AS node

FROM mcr.microsoft.com/dotnet/sdk:10.0
COPY --from=node /usr/local/ /usr/local/
ENV PATH="/root/.dotnet/tools:${PATH}"
RUN dotnet tool install --global fable --version 5.24.0

WORKDIR /workspace/src/WeatherApp.Client
COPY src/WeatherApp.Client/package.json ./
RUN npm install

EXPOSE 5173
