FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /source

# Restored separately so that code changes reuse the cached packages.
COPY global.json Directory.Build.props Directory.Packages.props ./
COPY src/RaindropReminder.Core/*.csproj src/RaindropReminder.Core/
COPY src/RaindropReminder.Web/*.csproj src/RaindropReminder.Web/
COPY src/RaindropReminder.Worker/*.csproj src/RaindropReminder.Worker/
RUN dotnet restore src/RaindropReminder.Web && dotnet restore src/RaindropReminder.Worker

COPY src/ src/
RUN dotnet publish src/RaindropReminder.Web -c Release --no-restore -o /out/web \
 && dotnet publish src/RaindropReminder.Worker -c Release --no-restore -o /out/worker

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS base
WORKDIR /app
# A volume mounted here inherits this ownership, which lets the non-root user write keys.
RUN mkdir /keys && chown $APP_UID /keys && chmod 700 /keys
ENV App__KeyRingPath=/keys
USER $APP_UID

FROM base AS worker
COPY --from=build /out/worker .
ENTRYPOINT ["dotnet", "RaindropReminder.Worker.dll"]

FROM base AS web
COPY --from=build /out/web .
EXPOSE 8080
ENTRYPOINT ["dotnet", "RaindropReminder.Web.dll"]
