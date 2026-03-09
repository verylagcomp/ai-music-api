FROM mcr.microsoft.com/dotnet/sdk:8.0 AS build
WORKDIR /src

COPY MusicGenBot.sln .
COPY src/MusicGenBot.Api/MusicGenBot.Api.csproj src/MusicGenBot.Api/
COPY src/MusicGenBot.Core/MusicGenBot.Core.csproj src/MusicGenBot.Core/
COPY src/MusicGenBot.DAL/MusicGenBot.DAL.csproj src/MusicGenBot.DAL/
COPY src/MusicGenBot.Integrations.ElevenLabs/MusicGenBot.Integrations.ElevenLabs.csproj src/MusicGenBot.Integrations.ElevenLabs/
COPY tests/MusicGenBot.Tests/MusicGenBot.Tests.csproj tests/MusicGenBot.Tests/

RUN dotnet restore

COPY . .

RUN dotnet publish src/MusicGenBot.Api/MusicGenBot.Api.csproj -c Release -o /app/publish


FROM mcr.microsoft.com/dotnet/aspnet:8.0
WORKDIR /app
COPY --from=build /app/publish .
EXPOSE 8080
ENV ASPNETCORE_URLS=http://+:8080
ENTRYPOINT ["dotnet", "MusicGenBot.Api.dll"]
