FROM mcr.microsoft.com/dotnet/sdk@sha256:18f02aea0d72255a99c7477c33cd4455edc1aa2bc610ac60278fe56d0880d9ca AS build
WORKDIR /src
COPY . .
RUN test "$(dotnet --version)" = "10.0.405" \
    && dotnet restore examples/Haby.RuntimeStartup.Consumer/Haby.RuntimeStartup.Consumer.csproj --configfile examples/Haby.RuntimeStartup.Consumer/NuGet.Config --locked-mode \
    && dotnet publish examples/Haby.RuntimeStartup.Consumer/Haby.RuntimeStartup.Consumer.csproj -c Release --no-restore -p:ContinuousIntegrationBuild=true -o /consumer
FROM mcr.microsoft.com/dotnet/runtime@sha256:30c4b55c34a648083774dd3bd81459eebbf55e667e60b7e690035d5369f2f559
LABEL org.opencontainers.image.source="https://github.com/hamstix/haby"
WORKDIR /app
COPY --from=build /consumer .
ENTRYPOINT ["dotnet", "Haby.RuntimeStartup.Consumer.dll"]
