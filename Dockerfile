# syntax=docker/dockerfile:1.5
FROM mcr.microsoft.com/dotnet/sdk:9.0 AS build
WORKDIR /source

COPY . .

RUN dotnet restore query-killer.sln

RUN dotnet publish \
    ./QueryKiller.AspNetCore/QueryKiller.AspNetCore.csproj \
    -c Release \
    -o /app

FROM mcr.microsoft.com/dotnet/aspnet:9.0
WORKDIR /app
COPY --from=build /app .
ENTRYPOINT ["dotnet", "QueryKiller.AspNetCore.dll"]
