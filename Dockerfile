# ---- build ----
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY HouseFinder.csproj ./
RUN dotnet restore
COPY . ./
RUN dotnet publish HouseFinder.csproj -c Release -o /app

# ---- run ----
FROM mcr.microsoft.com/dotnet/runtime:10.0
WORKDIR /app
COPY --from=build /app ./
# state/ (notified.json, settings.json) persists via a mounted volume — see compose.
VOLUME /app/state
# Default to the interactive bot; override with e.g. `docker run ... HouseFinder.dll all deals`.
ENTRYPOINT ["dotnet", "HouseFinder.dll"]
CMD ["bot"]
