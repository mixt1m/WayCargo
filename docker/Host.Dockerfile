FROM mcr.microsoft.com/dotnet/sdk:10.0.405 AS build
WORKDIR /src
ARG HOST_PROJECT
COPY global.json Directory.Build.props Directory.Packages.props ./
COPY src/ ./src/
RUN --mount=type=cache,id=waycargo-nuget,target=/root/.nuget/packages,sharing=locked \
    dotnet restore "src/Host/${HOST_PROJECT}/${HOST_PROJECT}.csproj" --locked-mode -m:2 \
    && dotnet publish "src/Host/${HOST_PROJECT}/${HOST_PROJECT}.csproj" -c Release --no-restore -o /app -m:2

FROM mcr.microsoft.com/dotnet/aspnet:10.0.16
RUN apt-get update \
    && apt-get install -y --no-install-recommends curl \
    && rm -rf /var/lib/apt/lists/*
WORKDIR /app
COPY --from=build /app .
RUN install -d -m 0700 -o "$APP_UID" /var/lib/waycargo/data-protection
USER $APP_UID
