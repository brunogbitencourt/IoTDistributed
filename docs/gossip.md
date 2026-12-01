# Gossip causal e recuperação de réplicas

## O que foi implementado

Cada nó executa um único banco PostgreSQL e assina o tópico MQTT de seu sensor proprietário. O recebimento gera uma atualização com relógio vetorial de três posições. A medição, o relógio aplicado e o log Gossip são persistidos na mesma transação.

O GossipWorker entra em contato com os dois peers configurados em PEERS periodicamente. Em cada ciclo:

1. Consulta o relógio aplicado do peer via GetGossipState.
2. Grava o último estado do peer em gossip_peer_knowledge.
3. Faz PULL com GetGossipUpdates, usando seu relógio aplicado local.
4. Aplica as atualizações recuperadas via ReceiveUpdateAsync, respeitando CanApply; eventos fora de ordem ficam pendentes.
5. Faz PUSH de suas atualizações ausentes no peer via PushGossipUpdates.

A seleção de lotes distribui as oportunidades entre as três origens para evitar starvation. Eventos repetidos são idempotentes; conteúdos divergentes com o mesmo GUID são rejeitados.

## O que acontece quando um nó cai

Ao interromper node-3, seus peers detectam falha de comunicação gRPC. node-1 e node-2 continuam recebendo os sensores TEMP-001 e PRESS-001, guardando seus eventos no log local.

Ao reiniciar node-3, o GossipWorker retoma as consultas e transporta os eventos que faltam, por PULL ou PUSH. Eventos cujas dependências causais ainda não estão satisfeitas permanecem no log e são aplicados posteriormente. A API de divergências e as contagens nos bancos permitem acompanhar a convergência.

Esta funcionalidade depende dos dados permanecerem em pelo menos um banco sobrevivente. Não há substituição automática de consumidor MQTT: durante a queda de node-3, novas publicações de LEVEL-001 podem não ser armazenadas em nenhum nó. O protocolo também não oferece as garantias de sessão do front-end descritas no modelo Gossip completo das aulas, pois os clientes ainda não propagam carimbos vetoriais.

Eventos gravados antes da migração para Gossip continuam em sensor_readings, mas não possuem metadados causais; não são reenviados por esse algoritmo. Para demonstrações isoladas pode-se iniciar com volumes limpos, mas nunca execute docker compose down -v sem desejar apagar as medições.

## Rodar com Docker

Na raiz do repositório:

    docker compose -f src/IoTDistributed.Node/compose.yml --profile demo up -d --build

Observação: o serviço db-init executa os scripts numerados da pasta database para db1, db2 e db3. A inicialização de cada NODE valida o NODE_ID e recupera o relógio persistido.

Consultar o status dos nós:

    docker compose -f src/IoTDistributed.Node/compose.yml logs --tail 100 node-1 node-2 node-3

Consultar o log Gossip do DB3:

    docker compose -f src/IoTDistributed.Node/compose.yml exec db3 psql -U iot -d iotdb -c "SELECT origin_node_id, COUNT(*) AS total, COUNT(applied_at) AS applied FROM gossip_update_log GROUP BY origin_node_id ORDER BY origin_node_id;"

## Experimento de recuperação

1. Deixe o simulador rodar e confira eventos aplicados nos três bancos.
2. Pare o processo do NODE 3:

       docker compose -f src/IoTDistributed.Node/compose.yml stop node-3

3. Aguarde novas medições de temperatura e pressão; verifique que DB3 não recebe as novas atualizações.
4. Para simplificar a comparação de contagens, pare o simulador:

       docker compose -f src/IoTDistributed.Node/compose.yml stop simulator

5. Restaure NODE 3:

       docker compose -f src/IoTDistributed.Node/compose.yml start node-3

6. Acompanhe logs e execute as mesmas consultas nos três bancos. Após a convergência os eventos do período de teste devem estar em todos os bancos, com o mesmo GUID e sem duplicações.

Se a contagem de sensor_readings incluir eventos históricos anteriores ao Gossip, compare somente os registros presentes em gossip_update_log. A convergência não ocorre instantaneamente: depende do intervalo, rede, lote e volume pendente.

## Testes

Testes unitários de VectorClock e do mapeamento Protobuf:

    dotnet test IotDistributed.slnx

Testes de integração com PostgreSQL isolado (PowerShell):

    $env:GOSSIP_TEST_CONNECTION_STRING = "Host=127.0.0.1;Port=5433;Database=iotdb_gossip_test;Username=iot;Password=admin"
    dotnet test tests/IoTDistributed.Node.Tests/IoTDistributed.Node.Tests.csproj --filter "FullyQualifiedName~GossipRepositoryIntegrationTests"

Se o banco de integração não estiver configurado, os testes que necessitam dele ficam marcados como ignorados. O workflow Gossip CI prepara um banco isolado e também executa uma demonstração de falha e convergência via Docker Compose.

## Configuração

- NODE_ID: 1, 2 ou 3.
- PEERS: lista delimitada por ponto e vírgula, no formato nodeId=http://host:8080.
- Gossip:IntervalSeconds: período entre ciclos; padrão 5 segundos.
- Gossip:BatchSize: máximo de atualizações por direção e peer; padrão 90 (aceita 3 a 300).
- Gossip:DeadlineSeconds: prazo de chamadas gRPC individuais; padrão 20 segundos.

## Limitações técnicas

- O projeto fixa três nós e três posições no relógio vetorial, sem mudança dinâmica de membros.
- O log persistente recupera eventos após a falha de um processo, desde que seu banco continue disponível; perda simultânea de todas as cópias não é recuperável.
- O algoritmo ainda não traz autenticação mútua gRPC nem proteção contra peers bizantinos.
- O RPC antigo ReplicateReading permanece declarado para compatibilidade, mas rejeita gravações: misturar replicação sem carimbo causal quebraria as garantias do Gossip.
- Não foram implementadas eleições de líder, consenso de quórum, failover de assinaturas MQTT, histórico de timestamps de sessão de clientes ou ordenação total entre atualizações concorrentes. O Gossip implementa ordenação causal e convergência eventual para eventos imutáveis.
