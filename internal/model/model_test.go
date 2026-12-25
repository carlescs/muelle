package model

import (
	"testing"
)

func TestPruneKeepsLastSuccess(t *testing.T) {
	st := &State{Stacks: []*Stack{{Name: "a"}}}
	for i := range 50 {
		d := st.Enqueue(Deployment{Stack: "a"})
		d.Status = Failed
		if i == 0 {
			d.Status = Success
		}
	}
	st.Prune()
	if len(st.Deployments) != keepDeployments+1 || st.Last("a", Succeeded) == nil {
		t.Fatalf("quedan %d", len(st.Deployments))
	}
}
