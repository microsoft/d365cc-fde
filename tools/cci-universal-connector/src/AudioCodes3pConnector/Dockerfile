FROM mcr.microsoft.com/dotnet/aspnet:9.0 AS base
WORKDIR /app
EXPOSE 5060/tcp
EXPOSE 5060/udp

FROM mcr.microsoft.com/dotnet/sdk:9.0 AS build
WORKDIR /src
COPY ["AudioCodes3pConnector.csproj", "."]
RUN dotnet restore "AudioCodes3pConnector.csproj"
COPY . .
RUN dotnet build "AudioCodes3pConnector.csproj" -c Release -o /app/build

FROM build AS publish
RUN dotnet publish "AudioCodes3pConnector.csproj" -c Release -o /app/publish \
    /p:UseAppHost=false

FROM base AS final
WORKDIR /app
COPY --from=publish /app/publish .

# Run as non-root
RUN adduser --disabled-password --gecos "" appuser && chown -R appuser /app
USER appuser

ENTRYPOINT ["dotnet", "AudioCodes3pConnector.dll"]
