FROM --platform=$BUILDPLATFORM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /source
ARG TARGETARCH

COPY global.json ./
COPY src/WeatherApi/WeatherApi.fsproj src/WeatherApi/
RUN dotnet restore src/WeatherApi/WeatherApi.fsproj -a $TARGETARCH

COPY src/WeatherApi/ src/WeatherApi/
RUN dotnet publish src/WeatherApi/WeatherApi.fsproj --configuration Release --no-restore -a $TARGETARCH --output /app/publish

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime
RUN apt-get update \
    && apt-get install --yes --no-install-recommends curl \
    && rm -rf /var/lib/apt/lists/*
WORKDIR /app
COPY --from=build /app/publish .
EXPOSE 5080
ENTRYPOINT ["dotnet", "WeatherApi.dll"]
