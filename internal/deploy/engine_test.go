package deploy_test

import (
	"context"
	"testing"

	"github.com/carlescs/muelle/internal/model"
	"github.com/carlescs/muelle/internal/testkit"
)

func TestMain(m *testing.M) { testkit.Main(m) }

func queued(f *testkit.Fixture) (names []string) {
	for _, d := range f.Engine.Store.Snapshot().Deployments {
		if d.Status == model.Queued {
			names = append(names, d.Stack+":"+d.Trigger+":"+d.Tag)
		}
	}
	return
}

func TestOnlyChangedStackIsQueued(t *testing.T) {
	f := testkit.New(t, map[string]string{"a/compose.yaml": testkit.Sleeper, "b/compose.yaml": testkit.Sleeper}, "a", "b")
	ctx := context.Background()
	testkit.Must(t, f.Engine.CheckRepo(ctx, "r1"))
	if q := queued(f); len(q) != 0 {
		t.Fatalf("sin cambios no debe encolar: %v", q)
	}
	f.Commit(map[string]string{"b/config.txt": "x"})
	testkit.Must(t, f.Engine.CheckRepo(ctx, "r1"))
	testkit.Must(t, f.Engine.CheckRepo(ctx, "r1"))
	if q := queued(f); len(q) != 1 || q[0] != "b:git:" {
		t.Fatalf("esperaba solo b: %v", q)
	}
	f.Git("rm", "-rq", "a")
	f.Git("commit", "-qm", "borra a")
	testkit.Must(t, f.Engine.CheckRepo(ctx, "r1"))
	if q := queued(f); len(q) != 1 {
		t.Fatalf("borrar la carpeta no debe desplegar: %v", q)
	}
}

func TestSupersedeKeepsTag(t *testing.T) {
	f := testkit.New(t, map[string]string{"a/compose.yaml": testkit.Sleeper}, "a")
	f.Engine.Enqueue(model.Deployment{Stack: "a", Trigger: "ci", Tag: "v2"})
	f.Engine.Enqueue(model.Deployment{Stack: "a", Trigger: "git"})
	if q := queued(f); len(q) != 1 || q[0] != "a:git:v2" {
		t.Fatalf("%v", q)
	}
}
