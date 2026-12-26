# syntax=docker/dockerfile:1

FROM mcr.microsoft.com/dotnet/sdk:8.0 AS build
WORKDIR /src

COPY MLADesk.Server/MLADesk.Server.csproj MLADesk.Server/
COPY Shared/ Shared/
RUN dotnet restore MLADesk.Server/MLADesk.Server.csproj

COPY MLADesk.Server/ MLADesk.Server/
RUN dotnet publish MLADesk.Server/MLADesk.Server.csproj -c Release -o /app/publish /p:UseAppHost=false

FROM mcr.microsoft.com/dotnet/aspnet:8.0 AS final
WORKDIR /app
COPY --from=build /app/publish .

ENV ASPNETCORE_URLS=http://0.0.0.0:8080
EXPOSE 8080

ENTRYPOINT ["dotnet", "MLADesk.Server.dll"]
