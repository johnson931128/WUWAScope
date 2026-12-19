const source = "https://github.com/johnson931128/WUWAScope/blob/d16c274a1a6b53b84ce97f97b5d890ca8faaaefc/src/runtimes/WUWAScope.Docker/";
const systems = [
  ["Redis", "Redis", "RedisLab", "Write to primary", "redis-cli SET", 144],
  ["Kafka", "Kafka", "KafkaLab", "Write latest record", "kafka-console-producer.sh", 161],
  ["ZooKeeper", "ZooKeeper", "ZooKeeperLab", "Write run znode", "zkCli.sh create / set", 122],
  ["HDFS", "Hdfs", "HdfsLab", "Write file", "hdfs dfs -put", 139],
  ["etcd", "Etcd", "EtcdRun", "Write & read baseline", "HTTP POST /v3/kv/put", 106,
    "EtcdWindow", "OnDeploy", "OnBaseline", "PutAsync"],
  ["教學排程", "TaskScheduling", "TeachingRun", "Submit job", "HTTP POST /submit", 75,
    "TeachingWindow", "Start", "Send", "SubmitAsync"]
];
const choices = document.querySelector("#choices");
const calls = document.querySelector("#calls");
function display([name, key, adapter, label, command, line, view = "ClusterLabWindow",
  deploy = "OnDeploy", action = "OnWrite", write = "WriteAsync"]) {
  for (const button of choices.children) {
    button.setAttribute("aria-pressed", String(button.textContent === name));
  }
  calls.replaceChildren();
  const rows = [
    ["選取範本", `OnTemplateChanged → DockerTemplate.${key}`],
    ["開啟視窗", `OnOpenPreview → ${view}（${adapter}）`],
    ["Deploy locally", `${view}.${deploy} → ${adapter}.DeployAsync → ComposeRun.StartProjectAsync`],
    [label, `${view}.${action} → ${adapter}.${write} → ${command}`]
  ];
  for (const [title, route] of rows) {
    const item = document.createElement("li");
    const heading = document.createElement("b");
    heading.textContent = title;
    const text = document.createElement("code");
    text.textContent = route;
    item.append(heading, text);
    calls.append(item);
  }
  const link = document.createElement("a");
  link.href = `${source}${adapter}.cs#L${line}`;
  link.textContent = `查看 ${adapter}.${write} 原始碼 ↗`;
  calls.lastElementChild.append(link);
}
for (const system of systems) {
  const button = document.createElement("button");
  button.textContent = system[0];
  button.addEventListener("click", () => display(system));
  choices.append(button);
}
display(systems[0]);
document.querySelector("#trace").hidden = false;
